using System.Globalization;
using CteLogLife.Bsoft;
using OpenCvSharp;

namespace CteLogLife.Tests;

/// <summary>
/// A "Geração de Contas a Pagar" that reacts: its labels are where Bsoft draws them, a click lands on
/// the field that is there, and what is typed stays in that field. The tests look at what each field
/// holds in the end instead of at coordinates.
/// </summary>
public sealed class PayableScreen
{
    private const int Dx = 100, Dy = 100; // where the window is on the fake screen

    private readonly TemplateStore _templates;
    private readonly Dictionary<string, Rect> _fields = [];
    private string? _focus;
    private string _clipboard = "";
    private string _picked = "";
    private int _x, _y;
    private long _lastClick = -1;
    private bool _control;
    private bool _selected;

    public FakeScreen Screen { get; } = new(1300, 660);
    public FakeDesktop Desktop { get; } = new();

    /// <summary>What each field holds now.</summary>
    public Dictionary<string, string> Values { get; } = [];

    /// <summary>The rows added to the apportionment, as "cost center=value".</summary>
    public List<string> Shares { get; } = [];

    /// <summary>What was typed in the supplier search, one entry per search.</summary>
    public List<string> Searches { get; } = [];

    /// <summary>Clicks that hit nothing the test knows.</summary>
    public List<string> StrayClicks { get; } = [];

    public bool Confirmed { get; private set; }
    public bool WindowOpen { get; private set; }

    /// <summary>Whether the supplier search finds something.</summary>
    public bool SupplierRegistered { get; set; } = true;

    /// <summary>
    /// What the name fields know. Like Bsoft, they complete what is typed with the first name that starts
    /// with it and hold nothing when there is none.
    /// </summary>
    public List<string> Names { get; } =
        ["EXA - EMPRESA EXEMPLO", "TST - EMPRESA TESTE", "SERVIÇOS DE TERCEIROS", "BANCO EXEMPLO S.A."];

    /// <summary>How many times a field still loses what was typed in it, as Bsoft does now and then.</summary>
    public Dictionary<string, int> Loses { get; } = [];

    /// <summary>What the key Down chooses in "Tipo", starting from "À Vista".</summary>
    public string BelowCash { get; set; } = "A Prazo";

    /// <summary>Whether a click on "Dt. 1º Vcto." and "Valor da 1ª Parcela" ticks the box.</summary>
    public bool BoxesWork { get; set; } = true;

    /// <summary>The document the screen behind shows after the confirmation (the typed one when null).</summary>
    public string? SavedDocument { get; set; }

    public string InternalId { get; set; } = "84207";

    public PayableScreen(TemplateStore templates)
    {
        _templates = templates;
        Desktop.OnEvent = React;
        ShowBehind();
    }

    // ------------------------------------------------------------------ drawing

    private void Put(string image, int x, int y) => Screen.Show(_templates.Image(image)!, x, y);

    private void Hide(string image, int x, int y)
    {
        var size = _templates.Image(image)!;
        using var empty = new Mat(size.Height, size.Width, MatType.CV_8UC3, new Scalar(240, 240, 240));
        Screen.Show(empty, x, y);
    }

    private void Field(string name, int left, int top, int right, int bottom) =>
        _fields[name] = new Rect(Dx + left, Dy + top, right - left, bottom - top);

    private void ShowBehind()
    {
        Screen.Blank();
        _fields.Clear();
        Put("guia_icms_incluir_f1-alt", 640, 20);
        _fields["incluir"] = new Rect(640, 20, 48, 12);
    }

    public void OpenWindow()
    {
        WindowOpen = true;
        Values.Clear();
        Shares.Clear();
        DrawWindow();
    }

    private void DrawWindow()
    {
        ShowBehind();
        Put("conta_pagar_cabecalho", Dx + 18, Dy + 38);
        Put("guia_icms_codigo_fornecedor-alt", Dx + 18, Dy + 54);
        Put("conta_pagar_centro_custo", Dx + 18, Dy + 118);
        Put("conta_pagar_tipo", Dx + 18, Dy + 213);
        Put("conta_pagar_parcelamento", Dx + 309, Dy + 212);
        Put("conta_pagar_aba_rateio", Dx + 18, Dy + 301);
        Put("conta_pagar_classificacao", Dx + 18, Dy + 324);
        Put("conta_pagar_local_cobranca", Dx + 18, Dy + 364);
        Put("conta_pagar_codigo_barras", Dx + 18, Dy + 404);
        Put("guia_icms_confirmar-alt", Dx + 178, Dy + 520);

        Field("documento", 69, 53, 187, 73);
        Field("emissao", 194, 53, 259, 73);
        Field("movimento", 282, 53, 347, 73);
        Field("valor", 372, 53, 465, 73);
        Field("lupa", 67, 94, 82, 111);
        Field("centro", 144, 133, 465, 152);
        Field("tipo", 18, 227, 89, 247);
        Field("parcelas", 95, 227, 121, 247);
        Field("primeiro vencimento", 145, 227, 173, 247);
        Field("caixa da data", 224, 214, 233, 223);
        Field("data", 223, 227, 285, 247);
        Field("parcelamento", 308, 227, 396, 247);
        Field("dias", 402, 227, 436, 247);
        Field("caixa do valor", 96, 254, 105, 263);
        Field("valor da primeira", 95, 267, 193, 287);
        Field("aba do rateio", 125, 302, 275, 318);
        Field("classificacao", 112, 339, 350, 358);
        Field("cobranca", 18, 379, 66, 398);
        Field("nome da cobranca", 112, 379, 350, 398);
        Field("codigo de barras", 18, 418, 483, 438);
        Field("observacao", 18, 458, 464, 503);
        Field("confirmar", 144, 518, 247, 541);
    }

    public void OpenSearch()
    {
        Put("busca_cliente_campo_cnpj-alt", 800, 300);
        Put("busca_cliente_confirmar-alt", 800, 500);
        _fields["cnpj"] = new Rect(800, 318, 120, 20);
        _fields["confirmar busca"] = new Rect(800, 500, 79, 23);
    }

    private void ShowSharesTab()
    {
        Hide("conta_pagar_aba_rateio", Dx + 18, Dy + 301);
        Hide("conta_pagar_classificacao", Dx + 18, Dy + 324);
        Hide("conta_pagar_local_cobranca", Dx + 18, Dy + 364);
        Hide("conta_pagar_codigo_barras", Dx + 18, Dy + 404);
        foreach (var name in new[] { "aba do rateio", "classificacao", "cobranca", "nome da cobranca",
                     "codigo de barras", "observacao" })
            _fields.Remove(name);
        Put("conta_pagar_rateio_incluir", Dx + 18, Dy + 330);
        Field("incluir rateio", 18, 330, 76, 346);
    }

    // ------------------------------------------------------------------ reacting

    private void React(string text)
    {
        var space = text.IndexOf(' ');
        var kind = space < 0 ? text : text[..space];
        var value = space < 0 ? "" : text[(space + 1)..];
        switch (kind)
        {
            case "move":
                var at = value.Split(',').Select(part => int.Parse(part, CultureInfo.InvariantCulture)).ToArray();
                (_x, _y) = (at[0], at[1]);
                break;
            case "click":
                Click();
                break;
            case "clipboard":
                _clipboard = value;
                break;
            case "down" when value == "Control":
                _control = true;
                break;
            case "up" when value == "Control":
                _control = false;
                break;
            case "char" when _control:
                if (value == "a") _selected = true;
                if (value == "v") Type(_clipboard);
                break;
            case "char":
                if (_focus is "tipo" or "parcelamento") _picked = value;
                else Type(value);
                break;
            case "person":
                Type(value.Length > 0 ? value : " ");
                break;
            case "tap":
                Tap(value);
                break;
        }
    }

    private string Now() => _focus is null ? "" : Values.GetValueOrDefault(_focus, "");

    private static long Cents(string money) => long.Parse(money.Replace(",", ""));

    private void Type(string text)
    {
        var before = _selected ? "" : Now();
        _selected = false;
        Set(before + text);
    }

    /// <summary>Leaving a field: a name is completed from the registry, and the bank's code brings its name.</summary>
    private void Leave()
    {
        if (_focus is not null && Loses.GetValueOrDefault(_focus) > 0)
        {
            Loses[_focus]--;
            Values[_focus] = "";
        }
        if (_focus is "centro" or "classificacao" or "rateio centro")
            Values[_focus] = Now().Length == 0
                ? ""
                : Names.FirstOrDefault(name => name.StartsWith(Now(), StringComparison.OrdinalIgnoreCase)) ?? "";
        if (_focus == "cobranca") Values["nome da cobranca"] = Now() == "501" ? "BANCO EXEMPLO S.A." : "";
        _focus = null;
    }

    private void Set(string text)
    {
        if (_focus is null) return;
        Values[_focus] = text;
        if (_focus == "cnpj" && text.Length > 0 && !_control) return;
        if (_focus == "cnpj" && text.Length > 0)
        {
            Searches.Add(text);
            if (SupplierRegistered) Put("busca_cliente_qtde_1-alt", 800, 440);
        }
    }

    private void Tap(string key)
    {
        switch (key)
        {
            case "Delete":
                Set("");
                break;
            case "Down" when _focus == "tipo":
                _picked = BelowCash;
                break;
            case "Enter" when _focus is "tipo" or "parcelamento":
                Pick();
                break;
            case "Tab" when _focus == "movimento":
                _focus = "valor";
                break;
            case "Enter" or "Tab":
                Leave();
                break;
        }
    }

    private void Pick()
    {
        if (_focus == "tipo")
        {
            Values["tipo"] = _picked == "p" ? "Parcelado" : _picked;
            // After "A Prazo" the keyboard goes to this box, and Bsoft draws a dotted frame around it.
            Put(Values["tipo"] == "A Prazo" ? "conta_pagar_data_1_vencimento-alt" : "conta_pagar_data_1_vencimento",
                Dx + 222, Dy + 212);
            Put("conta_pagar_valor_1_parcela", Dx + 94, Dy + 253);
            if (Values["tipo"] == "Parcelado") Put("conta_pagar_tipo_parcelado", Dx + 20, Dy + 230);
        }
        else
        {
            Values["parcelamento"] = _picked == "m" ? "Mensal" : "Com Intervalo";
            if (_picked == "m") Put("conta_pagar_parcelamento_mensal", Dx + 311, Dy + 230);
        }
        _focus = null;
    }

    private void Click()
    {
        // The option "Incluir Rateio" opens under the button.
        var hit = _fields.LastOrDefault(field => field.Value.Contains(new Point(_x, _y))).Key;
        if (hit is null)
        {
            StrayClicks.Add($"{_x},{_y}");
            return;
        }

        var second = Desktop.Now == _lastClick;
        _lastClick = Desktop.Now;
        _focus = hit;
        _selected = false;
        if (hit is "centro" or "classificacao" or "nome da cobranca" or "rateio centro") Desktop.CopyResult = Now();
        switch (hit)
        {
            case "incluir":
                OpenWindow();
                break;
            case "lupa":
                OpenSearch();
                break;
            case "confirmar busca":
                Values["fornecedor"] = Values.GetValueOrDefault("cnpj", "");
                Values.Remove("cnpj");
                _fields.Remove("cnpj");
                _fields.Remove("confirmar busca");
                DrawWindow();
                break;
            case "caixa da data" when BoxesWork:
                Values["caixa da data"] = "x";
                Hide("conta_pagar_data_1_vencimento", Dx + 222, Dy + 212);
                break;
            case "caixa do valor" when BoxesWork:
                Values["caixa do valor"] = "x";
                Hide("conta_pagar_valor_1_parcela", Dx + 94, Dy + 253);
                break;
            case "aba do rateio":
                ShowSharesTab();
                break;
            case "incluir rateio":
                Field("opcao incluir rateio", 20, 352, 120, 369);
                break;
            case "opcao incluir rateio":
                _fields.Remove("opcao incluir rateio");
                Hide("conta_pagar_rateio_incluir", Dx + 18, Dy + 330);
                Put("conta_pagar_rateio_janela", Dx + 18, Dy + 250);
                Field("rateio centro", 149, 265, 364, 284);
                Field("rateio valor", 373, 265, 444, 284);
                Field("rateio confirmar", 135, 305, 237, 328);
                break;
            case "rateio confirmar":
                Shares.Add($"{Values["rateio centro"]}={Values["rateio valor"]}");
                foreach (var name in new[] { "rateio centro", "rateio valor", "rateio confirmar" })
                {
                    Values.Remove(name);
                    _fields.Remove(name);
                }
                Hide("conta_pagar_rateio_janela", Dx + 18, Dy + 250);
                // Once the rows add up to the total, Bsoft greys the button out.
                Put(Shares.Sum(row => Cents(row.Split('=')[1])) == Cents(Values["valor"])
                    ? "conta_pagar_rateio_completo"
                    : "conta_pagar_rateio_incluir", Dx + 18, Dy + 330);
                break;
            case "confirmar":
                Confirmed = true;
                WindowOpen = false;
                var typed = Values.GetValueOrDefault("documento", "");
                ShowBehind();
                Put("conta_pagar_lancado_cabecalho", 640, 60);
                Put("conta_pagar_ident_interna", 1200, 500);
                _fields["documento gravado"] = new Rect(691, 75, 90, 20);
                _fields["ident interna"] = new Rect(1201, 514, 66, 20);
                Values["documento gravado"] = SavedDocument ?? typed;
                break;
            case "documento gravado":
                Desktop.CopyResult = SavedDocument ?? Values["documento gravado"];
                _focus = null;
                break;
            case "ident interna":
                Desktop.CopyResult = InternalId;
                _focus = null;
                break;
            case "emissao" or "movimento" or "data" when second:
                Set("");
                break;
        }
    }
}
