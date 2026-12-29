using System.Net;
using System.Text.Json;
using CteLogLife.Core.Automation;
using CteLogLife.Core.Flows;

namespace CteLogLife.Tests;

public class PayablesFlowTests : IDisposable
{
    private readonly TestRig _rig = new();
    private readonly PayablesFlow _flow;

    public PayablesFlowTests() => _flow = new PayablesFlow(_rig.Ctx);

    public void Dispose() => _rig.Dispose();

    private static string Ready(string id, string protocol, string extra = "") => $$"""
    { "supportId": "{{id}}", "protocol": "{{protocol}}", "subject": "Solicitação de pagamento",
      "origin": "Coletador", "originName": "COLETA RÁPIDA", "payable": {
        "document": "45{{protocol}}", "emissionDate": "2026-11-17", "totalInCents": 123456,
        "supplier": { "name": "FORNECEDOR", "document": "12345678000190" },
        "costCenter": { "code": 99, "description": "EXA" }, "financialClassification": { "code": "310", "description": "X" },
        "chargeLocationCode": "501", "barcode": null, "payment": { "type": "cash", "dueDate": "2026-12-05" },
        "apportionment": [], "note": "Atendimento LogLife {{protocol}}" {{extra}} } }
    """;

    private void Serve(string ready, Func<ApiCall, HttpResponseMessage?>? otherwise = null, string enabled = "true",
        string incomplete = "", string toReview = "") =>
        _rig.Http.Responder = call => call.Path == "/api/supports/bsoft-payables"
            ? FakeApi.Json($$"""{"enabled":{{enabled}},"ready":[{{ready}}],"incomplete":[{{incomplete}}],"toReview":[{{toReview}}]}""")
            : otherwise?.Invoke(call);

    /// <summary>The calls that change something, as "path body".</summary>
    private List<string> Writes() => _rig.Http.Calls
        .Where(call => call.Method == "POST" && call.Path.StartsWith("/api/supports/"))
        .Select(call => call.Path["/api/supports/".Length..] + Status(call.Body)).ToList();

    private static string Status(string body)
    {
        using var json = JsonDocument.Parse(body);
        return json.RootElement.TryGetProperty("status", out var status) ? " " + status.GetString() : "";
    }

    /// <summary>One field of the bodies sent to an address, in order (null when it was sent empty).</summary>
    private List<string?> Sent(string path, string field) => _rig.Http.To($"/api/supports/{path}").Select(call =>
    {
        using var json = JsonDocument.Parse(call.Body);
        return json.RootElement.GetProperty(field).GetString();
    }).ToList();

    /// <summary>The operator clicks Continuar on every question.</summary>
    private List<OperatorAttention> ContinueAlways()
    {
        var seen = new List<OperatorAttention>();
        _rig.Control.Changed += () =>
        {
            if (_rig.Control.Attention is not { } attention || seen.Contains(attention)) return;
            seen.Add(attention);
            _rig.Control.Resume();
        };
        return seen;
    }

    [Fact]
    public async Task Each_ready_request_is_reserved_launched_and_recorded_with_its_bsoft_number()
    {
        Serve(Ready("a", "1") + "," + Ready("b", "2"));
        var message = await _flow.RunAsync(fillOnly: false, CancellationToken.None);

        Assert.Equal("Processamento concluído!\n\nLançados: 2\nErros: 0", message);
        Assert.Equal(["a/bsoft-payable/claim", "a/bsoft-payable/result launched",
            "b/bsoft-payable/claim", "b/bsoft-payable/result launched"], Writes());
        Assert.Contains("\"bsoftInternalId\":\"84207\"", _rig.Http.To("/api/supports/a/bsoft-payable/result").Single().Body);

        var payable = _rig.Driver.Payables[0];
        Assert.Equal(("451", 123456L, "EXA", "X", "501", null as string), (payable.Document, payable.TotalInCents,
            payable.CostCenter, payable.FinancialClassification, payable.ChargeLocation, payable.Barcode));
        Assert.Equal(new CashPayment(new DateOnly(2026, 12, 5)), payable.Payment);
        Assert.False(_rig.Control.InCritical);
    }

    [Fact]
    public async Task Each_reservation_has_its_own_id_and_the_result_carries_it()
    {
        Serve(Ready("a", "1") + "," + Ready("b", "2"));
        await _flow.RunAsync(fillOnly: false, CancellationToken.None);

        var first = Assert.Single(Sent("a/bsoft-payable/claim", "claimId"));
        var second = Assert.Single(Sent("b/bsoft-payable/claim", "claimId"));
        Assert.True(Guid.TryParseExact(first, "D", out _));
        Assert.NotEqual(first, second);
        Assert.Equal([first], Sent("a/bsoft-payable/result", "claimId"));
        Assert.Equal([second], Sent("b/bsoft-payable/result", "claimId"));
    }

    [Fact]
    public async Task A_reservation_whose_answer_was_lost_is_repeated_with_the_same_id()
    {
        var answers = 0;
        _rig.Ctx.Api.RetryDelays = [TimeSpan.Zero];
        Serve(Ready("a", "1"), call => call.Path.EndsWith("/claim") && answers++ == 0
            ? FakeApi.Json("{}", HttpStatusCode.BadGateway)
            : null);
        var message = await _flow.RunAsync(fillOnly: false, CancellationToken.None);

        var ids = Sent("a/bsoft-payable/claim", "claimId");
        Assert.Equal(2, ids.Count);
        Assert.Equal(ids[0], ids[1]);
        Assert.Contains("Lançados: 1", message);
    }

    [Fact]
    public async Task Filling_only_waits_for_the_operator_and_marks_nothing()
    {
        Serve(Ready("a", "1"));
        var asked = ContinueAlways();
        var message = await _flow.RunAsync(fillOnly: true, CancellationToken.None);

        Assert.Contains("Preenchidos sem confirmar: 1", message);
        Assert.Contains("não foi confirmado", Assert.Single(asked).Message);
        Assert.Empty(Writes());
        Assert.False(_rig.Driver.LastPayableConfirmed);
    }

    [Fact]
    public async Task One_that_someone_else_reserved_is_left_alone()
    {
        Serve(Ready("a", "1") + "," + Ready("b", "2"), call => call.Path.EndsWith("a/bsoft-payable/claim")
            ? FakeApi.Json("""{"message":"já reservado"}""", HttpStatusCode.Conflict)
            : null);
        var message = await _flow.RunAsync(fillOnly: false, CancellationToken.None);

        Assert.Contains("Lançados: 1", message);
        Assert.Equal("452", Assert.Single(_rig.Driver.Payables).Document);
        Assert.DoesNotContain(Writes(), write => write.StartsWith("a/bsoft-payable/result"));
        Assert.Equal(QueueItemState.Skipped, _rig.Queue.Snapshot()[0].State);
    }

    [Fact]
    public async Task A_failure_before_confirming_gives_the_reservation_back_and_the_run_goes_on()
    {
        Serve(Ready("a", "1") + "," + Ready("b", "2"));
        _rig.Driver.BeforePayable = (payable, _) =>
        {
            if (payable.Document == "451") throw new ElementNotFoundException("conta_pagar_tipo");
        };
        var message = await _flow.RunAsync(fillOnly: false, CancellationToken.None);

        Assert.Contains("Lançados: 1\nErros: 1", message);
        Assert.Equal(["a/bsoft-payable/claim", "a/bsoft-payable/result released",
            "b/bsoft-payable/claim", "b/bsoft-payable/result launched"], Writes());
        Assert.Contains("conta_pagar_tipo", Assert.Single(Sent("a/bsoft-payable/result", "note")));
    }

    [Fact]
    public async Task A_failure_after_confirming_is_left_to_be_checked()
    {
        Serve(Ready("a", "1"));
        _rig.Driver.AfterPayable = _ => throw new TransmitUncertainException("sem prova");
        var message = await _flow.RunAsync(fillOnly: false, CancellationToken.None);

        Assert.Contains("1 para conferir no Bsoft", message);
        Assert.Equal(["a/bsoft-payable/claim", "a/bsoft-payable/result uncertain"], Writes());
        Assert.False(_rig.Control.InCritical);
    }

    [Fact]
    public async Task A_launched_one_is_never_given_back_when_recording_it_fails()
    {
        Serve(Ready("a", "1"), call => call.Path.EndsWith("/result")
            ? FakeApi.Json("""{"message":"fora do ar"}""", HttpStatusCode.InternalServerError)
            : null);
        await _flow.RunAsync(fillOnly: false, CancellationToken.None);

        Assert.DoesNotContain(Writes(), write => write.EndsWith("released"));
        Assert.Equal("lançado; falta registrar no sistema", _rig.Queue.Snapshot()[0].Result);
    }

    [Fact]
    public async Task Stopping_while_the_supplier_is_missing_gives_the_reservation_back()
    {
        Serve(Ready("a", "1") + "," + Ready("b", "2"));
        using var cancellation = new CancellationTokenSource();
        _rig.Control.Changed += () =>
        {
            if (_rig.Control.Attention is null || _rig.Control.IsStopRequested) return;
            _rig.Control.RequestStop();
            cancellation.Cancel(); // the Stop button does both
        };
        _rig.Driver.BeforePayable = (_, ask) => ask(new OperatorAttention("Fornecedor não cadastrado", "..."));
        var message = await _flow.RunAsync(fillOnly: false, cancellation.Token);

        Assert.Contains("interrompida", message);
        Assert.Equal(["a/bsoft-payable/claim", "a/bsoft-payable/result released"], Writes());
        Assert.Null(Assert.Single(Sent("a/bsoft-payable/result", "note")));
        Assert.All(_rig.Queue.Snapshot(), item => Assert.Equal(QueueItemState.Skipped, item.State));
    }

    [Fact]
    public async Task While_the_system_has_no_start_date_nothing_happens()
    {
        Serve(Ready("a", "1"), enabled: "false");
        Assert.Contains("não foi ligado", await _flow.RunAsync(fillOnly: false, CancellationToken.None));
        Assert.Empty(Writes());
        Assert.Empty(_rig.Driver.Payables);
    }

    [Fact]
    public async Task Data_that_does_not_add_up_is_shown_as_incomplete_instead_of_launched()
    {
        Serve(Ready("a", "1").Replace("\"apportionment\": []",
                """ "apportionment": [{"code":"99","description":"EXA","valueInCents":100},{"code":"41","description":"TST","valueInCents":200}] """)
              + "," + Ready("b", "2").Replace("\"cash\"", "\"outra\""),
            incomplete: """{"supportId":"c","protocol":"3","origin":"LLM","originName":null,"issues":["Sem documento"]}""",
            toReview: """
            {"supportId":"d","protocol":"4","origin":"LLM","claimId":"c-1","status":"uncertain","document":"77",
             "claimedBy":"FINANCEIRO","claimedAt":"2026-11-17T17:30:00.000Z","note":null}
            """);
        var list = await _flow.ListAsync(CancellationToken.None);

        Assert.Empty(list.Ready);
        Assert.Equal(["Sem documento", "A soma do rateio é diferente do valor total.", "Condição de pagamento desconhecida."],
            list.Incomplete.Select(item => item.IssuesText));
        var review = Assert.Single(list.ToReview);
        Assert.True(review.Uncertain);
        Assert.Equal("c-1", review.ClaimId);
        Assert.Equal("Documento 77 · FINANCEIRO · 17/11/2026 14:30", review.Detail);
        Assert.Equal("LLM", review.Support.OriginText);
    }

    [Theory]
    [InlineData("monthly", "null", null)]
    [InlineData("days", "15", 15)]
    public async Task Installments_are_read_with_their_interval(string interval, string days, int? expected)
    {
        Serve(Ready("a", "1").Replace("""{ "type": "cash", "dueDate": "2026-12-05" }""",
            $$"""{"type":"installments","installments":3,"firstDueDays":0,"interval":"{{interval}}","intervalDays":{{days}},"firstInstallmentInCents":61728}"""));
        var item = Assert.Single((await _flow.ListAsync(CancellationToken.None)).Ready);
        Assert.Equal(new InstallmentPayment(3, 0, expected, 61728), item.Payable.Payment);
    }

    [Theory]
    [InlineData(true, "launched")]
    [InlineData(false, "released")]
    public async Task The_operator_says_what_became_of_one_left_to_check(bool launched, string status)
    {
        var item = new ReviewPayable(new PayableSupport("d", "4", "", "LLM", ""), "c-1", true, "", "", "", "");
        await _flow.ResolveAsync(item, launched, CancellationToken.None);
        Assert.Equal([$"d/bsoft-payable/result {status}"], Writes());
        Assert.Equal(["c-1"], Sent("d/bsoft-payable/result", "claimId"));
    }
}
