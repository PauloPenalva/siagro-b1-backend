using FastReport;
using FastReport.Utils;

namespace SiagroB1.Application.Tests.Reports;

/// <summary>
/// Geometria do PDF "Devoluções com nota pendente" (teste no navegador N4: a Data saía "01/12/20…" e Cliente/Motivo
/// truncavam cedo). Mesmas medidas de <see cref="ContractPositionReportsLayoutTests"/>: 5,2 px por caractere a 7pt
/// (Consolas) + 4 px de margem de reticência + 4 px de padding; nada passa de 1084 px nem se sobrepõe.
/// </summary>
public class SalesReturnsPendingTaxDocumentLayoutTests
{
    private const float CharWidth = 5.2f;
    private const float TrimMargin = 4f;
    private const float Padding = 4f;
    private const float PageWidth = 1084f;

    private static Report Load()
    {
        Config.WebMode = true;
        var report = new Report();
        report.Load(Path.Combine(AppContext.BaseDirectory, "ReportTemplates", "SalesReturnsPendingTaxDocument.frx"));
        return report;
    }

    private static Dictionary<string, TextObject> Objects(Report report) =>
        report.AllObjects.OfType<TextObject>().ToDictionary(o => o.Name);

    private static float Required(int chars) => chars * CharWidth + TrimMargin + Padding;

    [Theory]
    [InlineData("txtDate")]
    [InlineData("txtResolvedAt")]
    public void Dates_fit_the_whole_day_month_year(string name)
    {
        using var report = Load();
        Assert.True(Objects(report)[name].Width >= Required("31/12/2026".Length),
            $"{name}: {Objects(report)[name].Width}px");
    }

    [Theory]
    [InlineData("txtCustomer", 200f)]
    [InlineData("txtReason", 150f)]
    public void Customer_and_reason_have_room(string name, float minimum)
    {
        using var report = Load();
        Assert.True(Objects(report)[name].Width >= minimum, $"{name}: {Objects(report)[name].Width}px");
    }

    /// <summary>Rodada residual 2 (Q6): o cabeçalho da última coluna saía ")ias" — todo cabeçalho cabe inteiro.</summary>
    [Fact]
    public void Every_header_fits_its_text()
    {
        using var report = Load();
        var problems = Objects(report).Values
            .Where(o => o.Name.StartsWith("hdr", StringComparison.Ordinal) && o.Width < Required(o.Text.Length))
            .Select(o => $"{o.Name} (\"{o.Text}\"): precisa {Required(o.Text.Length):0.#}px, tem {o.Width:0.#}px")
            .ToList();

        Assert.Empty(problems);
    }

    [Fact]
    public void Data_columns_fit_the_page_without_overlap_and_line_up_with_their_headers()
    {
        using var report = Load();
        var objects = Objects(report);
        var data = objects.Values.Where(o => o.Parent is DataBand).OrderBy(o => o.Left).ToList();

        Assert.NotEmpty(data);
        Assert.True(data[^1].Right <= PageWidth, $"última coluna termina em {data[^1].Right}px");
        for (var i = 1; i < data.Count; i++)
            Assert.True(data[i].Left >= data[i - 1].Right - 0.01f, $"{data[i - 1].Name} invade {data[i].Name}");

        foreach (var cell in data)
        {
            var header = objects["hdr" + cell.Name[3..]];
            Assert.Equal(cell.Left, header.Left);
            Assert.Equal(cell.Width, header.Width);
        }
    }
}
