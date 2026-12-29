using System.Globalization;
using System.Net;
using System.Text.Json;
using CteLogLife.Core.Api;
using CteLogLife.Core.Automation;

namespace CteLogLife.Core.Flows;

/// <summary>One finished LogLife request that becomes a payable in Bsoft.</summary>
/// <param name="Origin">Where it came from ("Coletador", "Agregado", "LLM", "Envio de NF").</param>
/// <param name="OriginName">The collector's or driver's name, when there is one.</param>
public sealed record PayableSupport(string SupportId, string Protocol, string Subject, string Origin, string OriginName)
{
    public string OriginText => OriginName.Length > 0 ? $"{Origin} · {OriginName}" : Origin;
}

public sealed record ReadyPayable(PayableSupport Support, Payable Payable);

/// <param name="Issues">What is missing, in words for the operator.</param>
public sealed record IncompletePayable(PayableSupport Support, IReadOnlyList<string> Issues)
{
    public string IssuesText => string.Join(" · ", Issues);
}

/// <summary>A request some run reserved without saying how it ended: only a person can tell.</summary>
/// <param name="ClaimId">The reservation that was listed: a newer one is not released in its place.</param>
public sealed record ReviewPayable(PayableSupport Support, string ClaimId, bool Uncertain, string Document,
    string ClaimedBy, string ClaimedAt, string Note)
{
    public string Situation => Uncertain
        ? "Confirmado, sem prova de que o Bsoft gravou"
        : "Reservado por uma execução que não terminou";

    public string Detail => string.Join(" · ", new[]
    {
        Document.Length > 0 ? $"Documento {Document}" : "", ClaimedBy, ClaimedAt, Note,
    }.Where(part => part.Length > 0));
}

/// <param name="Enabled">False while the system has no start date set: nothing is launched then.</param>
public sealed record PayablesList(bool Enabled, IReadOnlyList<ReadyPayable> Ready,
    IReadOnlyList<IncompletePayable> Incomplete, IReadOnlyList<ReviewPayable> ToReview);

/// <summary>
/// Enters in Bsoft ("Contas a Pagar") the finished requests the system lists as ready. The system keeps
/// the record of what was launched: each request is reserved before Bsoft is touched, and one that is
/// reserved is never taken again until its result is known.
/// </summary>
public sealed class PayablesFlow(FlowContext ctx)
{
    public async Task<PayablesList> ListAsync(CancellationToken ct)
    {
        var root = await ctx.Api.GetBsoftPayablesAsync(ct);
        var ready = new List<ReadyPayable>();
        var incomplete = root.Items("incomplete")
            .Select(item => new IncompletePayable(Support(item), item.Items("issues").Select(PyFormat.Json).ToList()))
            .ToList();
        foreach (var item in root.Items("ready"))
        {
            var support = Support(item);
            try
            {
                ready.Add(new ReadyPayable(support, ReadPayable(item)));
            }
            catch (FormatException ex)
            {
                incomplete.Add(new IncompletePayable(support, [ex.Message]));
            }
        }
        return new PayablesList(root.Get("enabled") is { ValueKind: JsonValueKind.True }, ready, incomplete,
            root.Items("toReview").Select(item => new ReviewPayable(Support(item), item.Str("claimId"),
                item.Str("status") == "uncertain", item.Str("document"), item.Str("claimedBy"),
                Moment(item.Str("claimedAt")), item.Str("note"))).ToList());
    }

    /// <summary>What the operator found in Bsoft about a request that was left to be checked.</summary>
    public Task ResolveAsync(ReviewPayable item, bool launched, CancellationToken ct) =>
        ctx.Api.ReportBsoftPayableAsync(item.Support.SupportId, item.ClaimId.Length > 0 ? item.ClaimId : null,
            launched ? "launched" : "released", null, launched ? "Conferido no Bsoft pelo operador." : null, ct);

    /// <param name="fillOnly">
    /// Fills each window and waits for the operator to look at it. Nothing is confirmed in Bsoft, and
    /// nothing is reserved or marked in the system.
    /// </param>
    public async Task<string> RunAsync(bool fillOnly, CancellationToken ct)
    {
        var list = await ListAsync(ct);
        if (!list.Enabled)
            return "⚠️ O lançamento de contas a pagar ainda não foi ligado no sistema LogLife (falta a data de início).";
        var rest = Rest(list);
        if (list.Ready.Count == 0) return "Nenhum atendimento pronto para lançar." + rest;

        var byId = list.Ready.ToDictionary(item => item.Support.SupportId);
        ctx.Queue.Load(fillOnly ? "Contas a pagar (sem confirmar)" : "Contas a pagar", list.Ready.Select(item =>
            new QueueItem(item.Support.SupportId, $"Atendimento {item.Support.Protocol}",
                $"{item.Support.OriginText} · {item.Payable.SupplierName} · R$ {Reais(item.Payable.TotalInCents)}")));
        ctx.Log.Info($"{list.Ready.Count} conta(s) a pagar para {(fillOnly ? "preencher, sem confirmar" : "lançar")}.");

        int done = 0, uncertain = 0, errors = 0;
        var stopped = false;
        IBsoftDriver? driver = null;
        while (true)
        {
            ReadyPayable? item = null;
            var claimId = Guid.NewGuid().ToString();
            var reserved = false;
            try
            {
                ctx.Control.Checkpoint();
                ct.ThrowIfCancellationRequested();
                if (ctx.Queue.TakeNext() is not { } next) break;
                item = byId[next.Id];

                driver ??= ctx.CreateDriver();
                if (!fillOnly)
                {
                    ctx.Queue.Step = "Reservando no sistema";
                    if (!await ClaimAsync(item, claimId)) continue;
                    reserved = true;
                }

                ctx.Queue.Step = "Preenchendo no Bsoft";
                ctx.Log.Info($"{(fillOnly ? "Preenchendo" : "Lançando")} o atendimento {item.Support.Protocol}: "
                             + $"{item.Payable.SupplierName}, R$ {Reais(item.Payable.TotalInCents)}");
                var internalId = driver.EnterPayable(item.Payable, AskOperator,
                    fillOnly ? null : ctx.Control.BeginCritical);

                if (fillOnly)
                {
                    AskOperator(new OperatorAttention("Confira o preenchimento",
                        $"O atendimento {item.Support.Protocol} foi preenchido e não foi confirmado.\n"
                        + "Confira a janela, clique em Cancelar nela e depois clique em Continuar."));
                    ctx.Queue.Finish(item.Support.SupportId, QueueItemState.Done, "preenchido, sem confirmar");
                }
                else
                {
                    // Saved in Bsoft: from here on it is never released, whatever happens to the record of it.
                    reserved = false;
                    ctx.Queue.Step = "Registrando no sistema";
                    var recorded = await ReportAsync(item, claimId, "launched", internalId, null);
                    ctx.Log.Info($"Atendimento {item.Support.Protocol} lançado no Bsoft (Ident. Interna {internalId}).");
                    ctx.Queue.Finish(item.Support.SupportId, QueueItemState.Done,
                        recorded ? $"lançado ({internalId})" : "lançado; falta registrar no sistema");
                }
                done++;
            }
            catch (TransmitUncertainException ex) when (item is not null)
            {
                uncertain++;
                ctx.Log.Error($"Atendimento {item.Support.Protocol}: {ex.Message} Confira no Bsoft se ele foi lançado.");
                await ReportAsync(item, claimId, "uncertain", null, ex.Message);
                ctx.Queue.Finish(item.Support.SupportId, QueueItemState.Failed, "conferir no Bsoft");
            }
            catch (OperationCanceledException)
            {
                if (item is not null)
                {
                    if (reserved) await ReportAsync(item, claimId, "released", null, null);
                    ctx.Queue.Finish(item.Support.SupportId, QueueItemState.Skipped, "interrompido");
                }
                ctx.Queue.SkipPending("interrompido");
                stopped = true;
                break;
            }
            catch (Exception ex) when (item is not null)
            {
                errors++;
                ctx.Log.Error($"Atendimento {item.Support.Protocol} não lançado: {ex.Message}");
                if (reserved) await ReportAsync(item, claimId, "released", null, ex.Message);
                ctx.Queue.Finish(item.Support.SupportId, QueueItemState.Failed, ex.Message);
            }
            finally
            {
                ctx.Control.EndCritical();
            }
        }

        var text = (stopped ? "Execução interrompida pelo operador.\n\n" : "Processamento concluído!\n\n")
                   + $"{(fillOnly ? "Preenchidos sem confirmar" : "Lançados")}: {done}\nErros: {errors}";
        if (uncertain > 0) text += $"\n\n⚠️ {uncertain} para conferir no Bsoft. Veja a lista em Utilitários, Contas a pagar.";
        return text + rest;
    }

    private void AskOperator(OperatorAttention attention)
    {
        if (!ctx.Control.WaitForOperator(attention)) throw new RunStoppedException();
    }

    /// <summary>
    /// Reserves a request. False (and the queue item closed) when another run already has it. Not
    /// cancellable: a call cut short could leave a reservation nobody knows about.
    /// </summary>
    private async Task<bool> ClaimAsync(ReadyPayable item, string claimId)
    {
        try
        {
            await ctx.Api.ClaimBsoftPayableAsync(item.Support.SupportId, claimId, CancellationToken.None);
            return true;
        }
        catch (ApiException ex) when (ex.Status == HttpStatusCode.Conflict)
        {
            ctx.Log.Warn($"Atendimento {item.Support.Protocol} já estava reservado ou lançado. Nada foi feito.");
            ctx.Queue.Finish(item.Support.SupportId, QueueItemState.Skipped, "já reservado ou lançado");
            return false;
        }
    }

    /// <summary>
    /// Tells the system how a reserved request ended. When that fails the request stays reserved, so it
    /// is not launched again by itself: it shows up in the list to be checked.
    /// </summary>
    private async Task<bool> ReportAsync(ReadyPayable item, string claimId, string status, string? internalId,
        string? note)
    {
        try
        {
            await ctx.Api.ReportBsoftPayableAsync(item.Support.SupportId, claimId, status, internalId, note,
                CancellationToken.None);
            return true;
        }
        catch (ApiException ex)
        {
            ctx.Log.Error($"O resultado do atendimento {item.Support.Protocol} não foi registrado no sistema ({ex.Message}). "
                          + "Ele fica na lista a conferir e não é lançado de novo sozinho.");
            return false;
        }
    }

    private static string Rest(PayablesList list)
    {
        var text = "";
        if (list.Incomplete.Count > 0) text += $"\n\n{list.Incomplete.Count} incompleto(s), fora do lançamento.";
        if (list.ToReview.Count > 0) text += $"\n\n{list.ToReview.Count} a conferir de execuções anteriores.";
        return text;
    }

    // ------------------------------------------------------------------ reading the system's answer

    private static PayableSupport Support(JsonElement item) => new(item.Str("supportId"), item.Str("protocol"),
        item.Str("subject"), item.Str("origin"), item.Str("originName"));

    private static Payable ReadPayable(JsonElement item)
    {
        var data = item.Get("payable") ?? throw new FormatException("O sistema não enviou os dados do lançamento.");
        var shares = data.Items("apportionment")
            .Select(share => new PayableShare(Required(share, "description"), Cents(share, "valueInCents"))).ToList();
        var total = Cents(data, "totalInCents");
        if (shares.Count > 0 && shares.Sum(share => share.ValueInCents) != total)
            throw new FormatException("A soma do rateio é diferente do valor total.");

        var barcode = data.Str("barcode");
        return new Payable(Required(data, "document"), Day(data, "emissionDate"), total,
            data.Get("supplier").Str("name"), Required(data.Get("supplier"), "document"),
            Required(data.Get("costCenter"), "description"),
            Required(data.Get("financialClassification"), "description"),
            Required(data, "chargeLocationCode"), barcode.Length > 0 ? barcode : null,
            ReadPayment(data.Get("payment"), total), shares, data.Str("note"));
    }

    private static PayablePayment ReadPayment(JsonElement? payment, long total)
    {
        switch (payment.Str("type"))
        {
            case "cash":
                return new CashPayment(Day(payment, "dueDate"));
            case "installments":
                var count = Whole(payment, "installments");
                var first = Cents(payment, "firstInstallmentInCents");
                if (count < 2 || first >= total) throw new FormatException("Parcelamento inválido.");
                return new InstallmentPayment((int)count, (int)Whole(payment, "firstDueDays"),
                    payment.Str("interval") switch
                    {
                        "monthly" => null,
                        "days" => (int)Whole(payment, "intervalDays"),
                        _ => throw new FormatException("Intervalo das parcelas desconhecido."),
                    }, first);
            default:
                throw new FormatException("Condição de pagamento desconhecida.");
        }
    }

    private static string Required(JsonElement? element, string name) =>
        element.Str(name) is { Length: > 0 } text ? text : throw new FormatException($"O sistema não enviou o campo '{name}'.");

    private static long Whole(JsonElement? element, string name) =>
        long.TryParse(element.Str(name), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? number
            : throw new FormatException($"O campo '{name}' não é um número inteiro.");

    private static long Cents(JsonElement? element, string name) =>
        Whole(element, name) is > 0 and var cents ? cents : throw new FormatException($"O campo '{name}' está zerado.");

    private static DateOnly Day(JsonElement? element, string name) =>
        DateOnly.TryParseExact(element.Str(name), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            ? day
            : throw new FormatException($"A data '{name}' é inválida.");

    /// <summary>A moment from the API in Brasília time ("" when there is none).</summary>
    private static string Moment(string text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var moment)
            ? moment.UtcDateTime.AddHours(-3).ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture)
            : "";

    private static string Reais(long cents) => (cents / 100m).ToString("N2", CultureInfo.GetCultureInfo("pt-BR"));
}
