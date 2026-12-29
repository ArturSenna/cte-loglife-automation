using System.Globalization;
using CteLogLife.Core.Automation;

namespace CteLogLife.Bsoft;

/// <summary>
/// "Geração de Contas a Pagar", the window the ICMS slips use too, filled from a finished LogLife
/// request. The labels are the anchors and the fields are clicked at a fixed distance from them, so a
/// field that has the keyboard (Bsoft draws it differently) is still found.
/// </summary>
public sealed partial class BsoftDriver
{
    // Labels shared with the ICMS slip.
    private const string PayableNew = "guia_icms_incluir_f1";
    private const string PayableSupplier = "guia_icms_codigo_fornecedor";
    private const string PayableConfirm = "guia_icms_confirmar";

    private const string PayableHeader = "conta_pagar_cabecalho";              // Empresa … Valor Total
    private const string PayableCostCenter = "conta_pagar_centro_custo";
    private const string PayableKind = "conta_pagar_tipo";                     // Tipo, Parcelas, 1° Vencimento
    private const string PayableKindInstallments = "conta_pagar_tipo_parcelado";
    private const string PayableFirstDate = "conta_pagar_data_1_vencimento";   // the box not ticked
    private const string PayableInterval = "conta_pagar_parcelamento";         // Parcelamento, Dias
    private const string PayableIntervalMonthly = "conta_pagar_parcelamento_mensal";
    private const string PayableFirstValue = "conta_pagar_valor_1_parcela";    // the box not ticked
    private const string PayableClassification = "conta_pagar_classificacao";
    private const string PayableChargeLocation = "conta_pagar_local_cobranca";
    private const string PayableBarcode = "conta_pagar_codigo_barras";
    private const string PayableSharesTab = "conta_pagar_aba_rateio";
    private const string PayableShareAdd = "conta_pagar_rateio_incluir";
    private const string PayableSharesComplete = "conta_pagar_rateio_completo";
    private const string PayableShareWindow = "conta_pagar_rateio_janela";

    // "Lançamento de Contas a Pagar", the screen behind, which shows what was saved.
    private const string SavedHeader = "conta_pagar_lancado_cabecalho";
    private const string SavedInternalId = "conta_pagar_ident_interna";

    private const int ReadAttempts = 5;

    /// <summary>Bsoft now and then loses what is typed in a field, so a wrong one is typed again before giving up.</summary>
    private const int TypeAttempts = 3;

    /// <summary>The last record read back, so an old one left on screen is not taken for a new one.</summary>
    private string? _lastInternalId;

    public string? EnterPayable(Payable payable, Action<OperatorAttention> askOperator, Action? pointOfNoReturn)
    {
        // A window left open by an item that failed still has that item's data in it.
        while (bot.Find(PayableHeader, M, 0) || bot.Find(CnpjField, M, 0))
            askOperator(new OperatorAttention("Janela aberta no Bsoft",
                "A janela \"Geração de Contas a Pagar\" ficou aberta com os dados de outro atendimento.\n"
                + "Clique em Cancelar nela e depois clique em Continuar."));

        bot.Step("Nova conta a pagar", PayableNew, bot.Click, waitMs: 30000);
        ChooseSupplier(payable, askOperator);
        FillPayableHeader(payable);

        if (payable.Payment is InstallmentPayment installments) FillInstallments(installments);
        else FillCashPayment((CashPayment)payable.Payment);

        ChooseByName("Classificação financeira", PayableClassification, 210, payable.FinancialClassification);
        FillChargeLocation(payable.ChargeLocation);

        if (payable.Barcode is { } barcode)
            bot.Step("Código de barras", PayableBarcode, () =>
            {
                Replace(100, 24, barcode);
                bot.Enter();
            }, redo: true);
        bot.Step("Observação", PayableBarcode, () => Replace(100, 76, payable.Note), redo: true);

        FillShares(payable.Shares);

        bot.Require(PayableConfirm, 30000);
        return pointOfNoReturn is null ? null : ConfirmPayable(payable, pointOfNoReturn);
    }

    // ------------------------------------------------------------------ supplier

    /// <summary>
    /// The supplier is always looked up by CNPJ/CPF: the name field completes what is typed with the
    /// first similar name, and several suppliers share a name. When Bsoft does not know it, the operator
    /// registers it and the search is done again.
    /// </summary>
    private void ChooseSupplier(Payable payable, Action<OperatorAttention> askOperator)
    {
        var document = FormatDocument(payable.SupplierDocument);
        for (var again = false; ; again = true)
        {
            // Registering the supplier may or may not have closed the search window.
            if (!bot.Find(CnpjField, M, again ? 1000 : 0))
                bot.Step("Abrir a busca do fornecedor", PayableSupplier,
                    () => bot.ClickRelative(56, bot.Last.Height - 1));

            if (TrySearchCnpj([document], "fornecedor", clearFirst: again)) break;

            log.Warn($"Fornecedor não encontrado no Bsoft: {payable.SupplierName} ({document}).");
            askOperator(new OperatorAttention("Fornecedor não cadastrado",
                $"O Bsoft não encontrou o fornecedor {payable.SupplierName}, CNPJ/CPF {document}.\n"
                + "Cadastre-o no Bsoft e depois clique em Continuar: o robô busca de novo."));
        }
        bot.Step("Confirmar o fornecedor", "busca_cliente_confirmar", bot.Click);
    }

    /// <summary>As the search field gets it in the CT-e emission: with dots, slash and dash.</summary>
    private static string FormatDocument(string document) => document.Length switch
    {
        14 => $"{document[..2]}.{document[2..5]}.{document[5..8]}/{document[8..12]}-{document[12..]}",
        11 => $"{document[..3]}.{document[3..6]}.{document[6..9]}-{document[9..]}",
        _ => document,
    };

    // ------------------------------------------------------------------ fields

    private void FillPayableHeader(Payable payable)
    {
        var emission = payable.Emission.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);

        bot.Step("Documento", PayableHeader, () => Replace(110, 25, payable.Document), redo: true);
        bot.Step("Data de emissão", PayableHeader, () => TypeDate(208, 25, emission), redo: true);
        // The value comes right after the date: Tab goes to it, as in the ICMS slip.
        bot.Step("Data de movimento e valor", PayableHeader, () =>
        {
            TypeDate(299, 25, emission);
            bot.TypeKeys(Money(payable.TotalInCents));
            bot.Tab();
        }, redo: true);
        ChooseCostCenter("Centro de custo", PayableCostCenter, 230, payable.CostCenter);
    }

    /// <summary>
    /// One payment on a given day. "À Vista" keeps the date locked, so the type is "A Prazo" (the option
    /// below it) with "Dt. 1º Vcto." ticked.
    /// </summary>
    private void FillCashPayment(CashPayment payment)
    {
        bot.Step("Tipo: a prazo", PayableKind, () => PickFromList(27, 24, () => bot.Press(Key.Down)));
        if (bot.Find(PayableKindInstallments, M, 300))
            throw new ElementNotFoundException(PayableKind,
                "A opção \"A Prazo\" não está logo abaixo de \"À Vista\" no campo Tipo.");

        bot.Step("Data do vencimento", PayableFirstDate, () =>
        {
            bot.ClickRelative(6, 7);
            TypeDate(35, 25, payment.DueDate.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture));
        });
        RequireTicked(PayableFirstDate, "Dt. 1º Vcto.");
    }

    private void FillInstallments(InstallmentPayment payment)
    {
        bot.Step("Tipo: parcelado", PayableKind, () => PickFromList(27, 24, () => bot.TypeKey("p")));
        bot.Require(PayableKindInstallments);

        bot.Step("Parcelas", PayableKind, () => TypeNumber(87, 24, payment.Installments), redo: true);
        bot.Step("Primeiro vencimento", PayableKind, () => TypeNumber(137, 24, payment.FirstDueDays), redo: true);

        var monthly = payment.IntervalDays is null;
        bot.Step("Parcelamento", PayableInterval,
            () => PickFromList(28, 25, () => bot.TypeKey(monthly ? "m" : "c")), redo: true);
        if (payment.IntervalDays is { } days)
        {
            if (bot.Find(PayableIntervalMonthly, M, 300))
                throw new ElementNotFoundException(PayableInterval,
                    "O campo Parcelamento continuou em \"Mensal\" em vez de \"Com Intervalo\".");
            bot.Step("Intervalo em dias", PayableInterval, () => TypeNumber(103, 25, days), redo: true);
        }
        else
        {
            bot.Require(PayableIntervalMonthly);
        }

        bot.Step("Valor da primeira parcela", PayableFirstValue, () =>
        {
            bot.ClickRelative(6, 6);
            bot.ClickRelative(38, 25);
            bot.SelectAll();
            bot.TypeKeys(Money(payment.FirstInstallmentInCents));
            bot.Tab();
        });
        RequireTicked(PayableFirstValue, "Valor da 1ª Parcela");
    }

    private void FillShares(IReadOnlyList<PayableShare> shares)
    {
        if (shares.Count == 0) return;

        bot.Step("Aba do rateio", PayableSharesTab, () => bot.ClickRelative(180, 8));
        foreach (var share in shares)
        {
            bot.Step("Incluir rateio", PayableShareAdd, () =>
            {
                bot.Click();
                bot.Wait(300);
                bot.ClickRelative(45, 31); // "Incluir Rateio", the first of the two options
            });
            ChooseCostCenter("Centro de custo do rateio", PayableShareWindow, 240, share.CostCenter);
            bot.Step("Valor do rateio", PayableShareWindow, () =>
            {
                bot.ClickRelative(376, 24);
                bot.SelectAll();
                bot.TypeKeys(Money(share.ValueInCents));
                bot.Tab();
            }, redo: true);
            bot.Step("Confirmar o rateio", PayableShareWindow, () => bot.ClickRelative(168, 66));
        }

        // Bsoft greys "Incluir" out once the rows add up to the total: the proof that all of them were taken.
        bot.Require(PayableSharesComplete);
    }

    /// <summary>
    /// The screen and Bsoft's API have different registries: "ABC - AB CLINICA" there can be
    /// "ABC - A.B. CLINICA EXEMPLO" here, under another code. What both share is the three-character
    /// acronym, unique in each. The few cost centers without one go by name.
    /// </summary>
    private void ChooseCostCenter(string field, string anchor, double dx, string name)
    {
        if (Acronym(name) is { } acronym)
            Choose(field, anchor, dx, name, acronym, chosen => Acronym(chosen) == acronym);
        else
            ChooseByName(field, anchor, dx, name);
    }

    private static string? Acronym(string name)
    {
        var text = name.Trim().ToUpperInvariant();
        return text.Length >= 3 && text[..3].All(char.IsAsciiLetterOrDigit) &&
               (text.Length == 3 || !char.IsLetterOrDigit(text[3]))
            ? text[..3]
            : null;
    }

    private void ChooseByName(string field, string anchor, double dx, string name) =>
        Choose(field, anchor, dx, name, name, chosen => SameName(chosen, name));

    /// <summary>
    /// The field completes what is typed with the first name that starts like it, and stays empty when
    /// there is none, so what it holds in the end is read back.
    /// </summary>
    private void Choose(string field, string anchor, double dx, string name, string typed, Func<string, bool> isRight)
    {
        var chosen = "";
        for (var attempt = 1; attempt <= TypeAttempts; attempt++)
        {
            bot.Step(field, anchor, () =>
            {
                bot.ClickRelative(dx, 24);
                bot.SelectAll();
                bot.TypeLikeAPerson(typed, 80);
                bot.Tab();
            }, redo: true);

            chosen = ReadField(anchor, dx, 24);
            if (isRight(chosen)) return;
        }
        throw new ElementNotFoundException(anchor, $"{field}: o Bsoft não tem \"{name}\" nesta tela "
            + (chosen.Length > 0 ? $"(o campo ficou com \"{chosen}\")." : "(o campo ficou vazio)."));
    }

    private static bool SameName(string one, string other) =>
        string.Compare(OneSpaced(one), OneSpaced(other), CultureInfo.InvariantCulture,
            CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) == 0;

    private static string OneSpaced(string text) =>
        string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>The bank goes by the code finance uses on this screen. An unknown code leaves the name empty.</summary>
    private void FillChargeLocation(string code)
    {
        for (var attempt = 1; attempt <= TypeAttempts; attempt++)
        {
            bot.Step("Local de cobrança", PayableChargeLocation, () =>
            {
                Replace(22, 24, code);
                bot.Tab();
            }, redo: true);
            if (ReadField(PayableChargeLocation, 210, 24).Length > 0) return;
        }
        throw new ElementNotFoundException(PayableChargeLocation,
            $"Local de cobrança: o Bsoft não reconheceu o código {code}.");
    }

    private void Replace(double dx, double dy, string text)
    {
        bot.ClickRelative(dx, dy);
        bot.SelectAll();
        bot.PasteText(text);
    }

    private void TypeNumber(double dx, double dy, int number)
    {
        bot.ClickRelative(dx, dy);
        bot.SelectAll();
        bot.TypeKeys(number.ToString(CultureInfo.InvariantCulture));
        bot.Tab();
    }

    private void TypeDate(double dx, double dy, string date)
    {
        bot.DoubleClickRelative(dx, dy);
        bot.TypeKeys(date);
        bot.Tab();
    }

    /// <summary>Opens a list, chooses and leaves the field, so the choice is drawn without the highlight.</summary>
    private void PickFromList(double dx, double dy, Action choose)
    {
        bot.ClickRelative(dx, dy);
        choose();
        bot.Enter();
        bot.Tab();
    }

    /// <summary>The image of the box is the empty one: still finding it means the click did not tick it.</summary>
    private void RequireTicked(string label, string name)
    {
        if (bot.Find(label, M, 0))
            throw new ElementNotFoundException(label, $"A caixa \"{name}\" não ficou marcada.");
    }

    private static string Money(long cents) =>
        (cents / 100m).ToString("0.00", CultureInfo.InvariantCulture).Replace('.', ',');

    // ------------------------------------------------------------------ saving

    /// <summary>
    /// Confirms and reads the saved record on the screen behind. Only the same document with an
    /// "Ident. Interna" of its own proves that Bsoft saved it.
    /// </summary>
    private string ConfirmPayable(Payable payable, Action pointOfNoReturn)
    {
        // The button was found right before this, and that was the last place where a pause could start.
        pointOfNoReturn();
        try
        {
            bot.Click();
            bot.Require(SavedHeader, 60000);

            var document = "";
            for (var attempt = 1; attempt <= ReadAttempts; attempt++)
            {
                document = ReadField(SavedHeader, 80, 24);
                var internalId = ReadField(SavedInternalId, 36, 24);
                if (string.Equals(document, payable.Document, StringComparison.OrdinalIgnoreCase) &&
                    internalId.Length > 0 && internalId.All(char.IsAsciiDigit) && internalId != _lastInternalId)
                    return _lastInternalId = internalId;
                bot.Sleep(500 * attempt);
            }
            throw new TransmitUncertainException(
                $"O Bsoft não mostrou o lançamento gravado do documento {payable.Document}"
                + (document.Length > 0 ? $" (a tela mostra o documento {document})." : "."));
        }
        catch (Exception ex) when (ex is not (TransmitUncertainException or OperationCanceledException))
        {
            throw new TransmitUncertainException(
                $"O lançamento foi confirmado, mas não foi possível conferi-lo na tela: {ex.Message}", ex);
        }
    }

    /// <summary>What a field holds, through the clipboard ("" when it could not be read).</summary>
    private string ReadField(string label, double dx, double dy)
    {
        bot.Require(label);
        // Clear first: only what shows up after this point came from the field.
        bot.ClearClipboard();
        bot.ClickRelative(dx, dy);
        bot.SelectAll();
        bot.Control('c');
        var deadline = bot.Now + 1000;
        while (true)
        {
            var text = (bot.ClipboardNow() ?? "").Trim();
            if (text.Length > 0 || bot.Now >= deadline) return text;
            bot.Sleep(100);
        }
    }
}
