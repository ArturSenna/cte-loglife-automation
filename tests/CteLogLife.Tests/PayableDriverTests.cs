using CteLogLife.Bsoft;
using CteLogLife.Core.Automation;

namespace CteLogLife.Tests;

/// <summary>What ends up in each field of "Geração de Contas a Pagar", and what counts as launched.</summary>
public class PayableDriverTests : IDisposable
{
    private static readonly Payable Cash = new("4512", new DateOnly(2026, 11, 17), 123456, "FORNECEDOR EXEMPLO",
        "12345678000190", "EXA - EMPRESA EXEMPLO", "SERVIÇOS DE TERCEIROS", "501", null, new CashPayment(new DateOnly(2026, 12, 5)), [],
        "Atendimento LogLife 20431");

    private readonly TemplateStore _templates = new(Path.Combine(AppContext.BaseDirectory, "Templates"));
    private readonly RunControl _control = new();
    private readonly ListLog _log = new();
    private readonly PayableScreen _screen;
    private readonly BsoftDriver _driver;
    private readonly List<OperatorAttention> _asked = [];

    public PayableDriverTests()
    {
        _screen = new PayableScreen(_templates);
        // Fixed waits: the same is sent, without a look at the screen after every key.
        _driver = new BsoftDriver(new DesktopBot(_templates, _screen.Screen, _control, _log, desktop: _screen.Desktop)
        {
            Adaptive = false,
        }, _log);
    }

    public void Dispose()
    {
        _driver.Dispose();
        _templates.Dispose();
    }

    private string? Launch(Payable payable, Action<OperatorAttention>? answer = null)
    {
        try
        {
            return _driver.EnterPayable(payable, attention =>
            {
                _asked.Add(attention);
                if (answer is null) throw new RunStoppedException();
                answer(attention);
            }, _control.BeginCritical);
        }
        finally
        {
            _control.EndCritical();
        }
    }

    private void Holds(params (string Field, string Text)[] expected)
    {
        foreach (var (field, text) in expected)
            Assert.True(_screen.Values.GetValueOrDefault(field) == text,
                $"{field}: esperado \"{text}\", ficou \"{_screen.Values.GetValueOrDefault(field)}\"");
        Assert.Empty(_screen.StrayClicks);
    }

    [Fact]
    public void A_cash_payment_is_due_on_the_suggested_date()
    {
        Assert.Equal("84207", Launch(Cash));

        Holds(("fornecedor", "12.345.678/0001-90"), ("documento", "4512"), ("emissao", "17/11/2026"),
            ("movimento", "17/11/2026"), ("valor", "1234,56"), ("centro", "EXA - EMPRESA EXEMPLO"), ("tipo", "A Prazo"),
            ("caixa da data", "x"), ("data", "05/12/2026"), ("classificacao", "SERVIÇOS DE TERCEIROS"), ("cobranca", "501"),
            ("observacao", "Atendimento LogLife 20431"));
        string[] untouched = ["codigo de barras", "parcelas", "primeiro vencimento", "parcelamento", "dias",
            "caixa do valor", "valor da primeira"];
        Assert.All(untouched, field => Assert.DoesNotContain(field, _screen.Values.Keys));
        Assert.True(_screen.Confirmed);
        Assert.Empty(_asked);
    }

    [Fact]
    public void Monthly_installments_fill_the_whole_group()
    {
        Launch(Cash with { Payment = new InstallmentPayment(3, 10, null, 61728) });

        Holds(("tipo", "Parcelado"), ("parcelas", "3"), ("primeiro vencimento", "10"), ("parcelamento", "Mensal"),
            ("caixa do valor", "x"), ("valor da primeira", "617,28"));
        Assert.All(["dias", "caixa da data", "data"], field => Assert.DoesNotContain(field, _screen.Values.Keys));
    }

    [Fact]
    public void Installments_with_an_interval_and_a_bar_code()
    {
        Launch(Cash with { Barcode = "85810000000456700010", Payment = new InstallmentPayment(2, 0, 15, 100000) });

        Holds(("parcelas", "2"), ("primeiro vencimento", "0"), ("parcelamento", "Com Intervalo"), ("dias", "15"),
            ("valor da primeira", "1000,00"), ("codigo de barras", "85810000000456700010"),
            ("observacao", "Atendimento LogLife 20431"));
    }

    [Fact]
    public void Each_cost_center_gets_its_own_row()
    {
        Launch(Cash with { Shares = [new PayableShare("EXA - EMPRESA EXEMPLO", 100000), new PayableShare("TST - EMPRESA TESTE", 23456)] });

        Assert.Equal(["EXA - EMPRESA EXEMPLO=1000,00", "TST - EMPRESA TESTE=234,56"], _screen.Shares);
        Assert.True(_screen.Confirmed);
        Holds(("centro", "EXA - EMPRESA EXEMPLO"));
    }

    [Fact]
    public void An_apportionment_that_bsoft_does_not_see_as_complete_is_not_confirmed()
    {
        Assert.Throws<ElementNotFoundException>(() =>
        {
            Launch(Cash with { Shares = [new PayableShare("EXA - EMPRESA EXEMPLO", 100000), new PayableShare("TST - EMPRESA TESTE", 23455)] });
        });
        Assert.False(_screen.Confirmed);
    }

    [Fact]
    public void A_cpf_is_searched_with_its_own_punctuation()
    {
        Launch(Cash with { SupplierDocument = "12345678909" });
        Assert.Equal(["123.456.789-09"], _screen.Searches);
    }

    [Fact]
    public void An_unknown_supplier_is_searched_again_after_the_operator_registers_it()
    {
        _screen.SupplierRegistered = false;
        Launch(Cash, _ => _screen.SupplierRegistered = _asked.Count == 2);

        Assert.Equal(2, _asked.Count);
        Assert.All(_asked, attention =>
        {
            Assert.Contains("FORNECEDOR EXEMPLO", attention.Message);
            Assert.Contains("12.345.678/0001-90", attention.Message);
        });
        Assert.Equal(Enumerable.Repeat("12.345.678/0001-90", 3), _screen.Searches);
        Holds(("documento", "4512"));
        Assert.True(_screen.Confirmed);
    }

    [Fact]
    public void Stopping_at_an_unknown_supplier_saves_nothing()
    {
        _screen.SupplierRegistered = false;
        Assert.Throws<RunStoppedException>(() => { Launch(Cash); });
        Assert.False(_screen.Confirmed);
        Assert.DoesNotContain("documento", _screen.Values.Keys);
    }

    [Fact]
    public void Filling_only_leaves_the_window_open_and_unconfirmed()
    {
        Assert.Null(_driver.EnterPayable(Cash, _ => throw new RunStoppedException(), null));
        Holds(("documento", "4512"), ("observacao", "Atendimento LogLife 20431"));
        Assert.False(_screen.Confirmed);
        Assert.True(_screen.WindowOpen);
    }

    [Fact]
    public void A_window_left_open_has_to_be_closed_first()
    {
        _screen.OpenWindow();
        Assert.Throws<RunStoppedException>(() => { Launch(Cash); });
        Assert.Contains("ficou aberta", Assert.Single(_asked).Message);
        Assert.Empty(_screen.Searches);
    }

    // ------------------------------------------------------------------ stopping before a wrong launch

    [Fact]
    public void Without_the_option_for_a_single_dated_payment_nothing_is_saved()
    {
        _screen.BelowCash = "Parcelado";
        var error = Assert.Throws<ElementNotFoundException>(() => { Launch(Cash); });
        Assert.Contains("A Prazo", error.Message);
        Assert.False(_screen.Confirmed);
    }

    [Theory]
    [InlineData("NAO - NAO EXISTE", "ficou vazio")]
    [InlineData("VIAGENS DE FROTA", "VIAGENS DE FROTA PROPRIA")]
    public void A_cost_center_that_bsoft_does_not_show_by_that_name_stops_the_launch(string name, string shown)
    {
        _screen.Names.Add("VIAGENS DE FROTA PROPRIA");
        var error = Assert.Throws<ElementNotFoundException>(() => { Launch(Cash with { CostCenter = name }); });
        Assert.Contains("Centro de custo", error.Message);
        Assert.Contains(name, error.Message);
        Assert.Contains(shown, error.Message);
        Assert.False(_screen.Confirmed);
    }

    [Theory]
    [InlineData("ABC - AB CLINICA", "ABC - A.B. CLINICA EXEMPLO")]
    [InlineData("HEX - FUNDACAO EXEMPLO", "HEX – HOSPITAL EXEMPLO")]
    [InlineData("CEX", "CEX-CONSULTORIA EXEMPLO")]
    [InlineData("gx4 - LABORATORIO", "GX4 - LABORATORIO EXEMPLO")]
    public void A_cost_center_is_the_one_with_the_same_acronym(string name, string onScreen)
    {
        _screen.Names.Add(onScreen);
        Launch(Cash with { CostCenter = name });
        Holds(("centro", onScreen));
        Assert.True(_screen.Confirmed);
    }

    [Fact]
    public void A_longer_word_with_the_same_start_is_not_the_acronym()
    {
        _screen.Names.Add("SISTEMA - OUTRA EMPRESA");
        Assert.Throws<ElementNotFoundException>(() => { Launch(Cash with { CostCenter = "SIS - EMPRESA" }); });
        Assert.False(_screen.Confirmed);
    }

    [Theory]
    [InlineData("centro")]
    [InlineData("classificacao")]
    [InlineData("cobranca")]
    public void What_a_field_lost_is_typed_again(string field)
    {
        _screen.Loses[field] = 1;
        Launch(Cash);
        Holds(("centro", "EXA - EMPRESA EXEMPLO"), ("classificacao", "SERVIÇOS DE TERCEIROS"), ("cobranca", "501"),
            ("nome da cobranca", "BANCO EXEMPLO S.A."));
        Assert.True(_screen.Confirmed);
    }

    [Theory]
    [InlineData("centro", "Centro de custo")]
    [InlineData("classificacao", "Classificação financeira")]
    [InlineData("cobranca", "Local de cobrança")]
    public void A_field_that_stays_empty_stops_the_launch(string field, string name)
    {
        _screen.Loses[field] = int.MaxValue;
        var error = Assert.Throws<ElementNotFoundException>(() => { Launch(Cash); });
        Assert.Contains(name, error.Message);
        Assert.False(_screen.Confirmed);
    }

    [Fact]
    public void A_classification_completed_with_a_longer_name_stops_the_launch()
    {
        var error = Assert.Throws<ElementNotFoundException>(() =>
        {
            Launch(Cash with { FinancialClassification = "SERVIÇOS" });
        });
        Assert.Contains("SERVIÇOS DE TERCEIROS", error.Message);
        Assert.False(_screen.Confirmed);
    }

    [Fact]
    public void A_wrong_cost_center_in_the_apportionment_stops_the_launch()
    {
        Assert.Throws<ElementNotFoundException>(() =>
        {
            Launch(Cash with { Shares = [new PayableShare("NAO - NAO EXISTE", 100000), new PayableShare("EXA - EMPRESA EXEMPLO", 23456)] });
        });
        Assert.Empty(_screen.Shares);
        Assert.False(_screen.Confirmed);
    }

    [Fact]
    public void A_charge_location_that_bsoft_does_not_know_stops_the_launch()
    {
        var error = Assert.Throws<ElementNotFoundException>(() => { Launch(Cash with { ChargeLocation = "7" }); });
        Assert.Contains("Local de cobrança", error.Message);
        Assert.False(_screen.Confirmed);
    }

    [Fact]
    public void Accents_and_capitals_do_not_make_a_different_name()
    {
        _screen.Names[2] = "Servicos de Terceiros";
        _screen.Names.Add("SERVIÇOS DE TERCEIROS");
        Launch(Cash);
        Assert.True(_screen.Confirmed);
    }

    [Fact]
    public void A_box_that_did_not_get_ticked_stops_the_launch()
    {
        _screen.BoxesWork = false;
        var error = Assert.Throws<ElementNotFoundException>(() => { Launch(Cash); });
        Assert.Contains("Dt. 1º Vcto.", error.Message);
        Assert.False(_screen.Confirmed);
    }

    // ------------------------------------------------------------------ proof that it was saved

    [Fact]
    public void Another_document_on_the_screen_behind_is_not_proof()
    {
        _screen.SavedDocument = "999";
        var error = Assert.Throws<TransmitUncertainException>(() => { Launch(Cash); });
        Assert.Contains("999", error.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    public void Without_an_internal_id_it_is_uncertain(string internalId)
    {
        _screen.InternalId = internalId;
        Assert.Throws<TransmitUncertainException>(() => { Launch(Cash); });
        Assert.True(_screen.Confirmed);
    }

    [Fact]
    public void The_record_of_the_launch_before_does_not_prove_this_one()
    {
        Assert.Equal("84207", Launch(Cash));
        Assert.Throws<TransmitUncertainException>(() => { Launch(Cash); });
        _screen.InternalId = "84208";
        Assert.Equal("84208", Launch(Cash));
    }
}
