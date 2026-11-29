using System.Collections.Immutable;
using AccountProcessor.Core.Services;
using OfficeOpenXml;

namespace AccountProcessor.Tests.Shared;

public record ExportedRow(string Description, decimal Amount);

public record ExportedSection(string Name, ImmutableArray<ExportedRow> Rows);

public record ExportedCategory(string Name, decimal Total, ImmutableArray<ExportedSection> Sections)
{
    public ExportedSection Section(string name) =>
        Sections.SingleOrDefault(x => x.Name == name)
        ?? throw new InvalidOperationException($"No section '{name}' in category '{Name}'. Found: {string.Join(", ", Sections.Select(s => s.Name))}");
}

public record ExportedSummary(ImmutableArray<ExportedCategory> Categories, decimal NetAmount)
{
    public ExportedCategory Category(CategoryHeader header) =>
        Categories.Single(x => x.Name == header.Name);
}

/// <summary>
/// Parses the "categorised transactions" xlsx produced by <see cref="ExcelFileHandler.ExportCategorisedTransactionsToExcel"/>.
/// Layout: each category is a pair of columns (description, amount). Row 1 has the category name and total.
/// Beneath: a section name row (no amount), then transaction rows, then a blank row before the next section.
/// </summary>
public static class CategorisedExcelReader
{
    private const string _netAmountHeader = "Net Amount";

    public static ExportedSummary Read(byte[] xlsx)
    {
        ExcelPackage.License.SetNonCommercialPersonal("AccountProcessor");
        using var package = new ExcelPackage(new MemoryStream(xlsx));
        var sheet = package.Workbook.Worksheets.Single();
        var categoryNames = CategoryHeader.AllValues.Select(x => x.Name).ToImmutableHashSet();
        var lastRow = sheet.Dimension.End.Row;

        var categories = new List<ExportedCategory>();
        decimal? net = null;
        for (var col = 1; col <= sheet.Dimension.End.Column; col++)
        {
            var header = sheet.Cells[1, col].Text;
            if (header == _netAmountHeader)
            {
                net = _ToDecimal(sheet.Cells[1, col + 1].Value);
                continue;
            }
            if (!categoryNames.Contains(header))
            {
                continue;
            }

            var sections = new List<ExportedSection>();
            string? currentSection = null;
            var rows = new List<ExportedRow>();
            for (var row = 2; row <= lastRow + 1; row++)
            {
                var text = row <= lastRow ? sheet.Cells[row, col].Text : "";
                var amount = row <= lastRow ? sheet.Cells[row, col + 1].Value : null;
                if (text.Length == 0)
                {
                    Flush();
                    continue;
                }
                if (currentSection == null)
                {
                    currentSection = text; //First non-blank after a gap is a section header
                    continue;
                }
                rows.Add(new ExportedRow(text, _ToDecimal(amount)));
            }

            categories.Add(new ExportedCategory(header, _ToDecimal(sheet.Cells[1, col + 1].Value), [..sections]));

            void Flush()
            {
                if (currentSection != null)
                {
                    sections.Add(new ExportedSection(currentSection, [..rows]));
                }
                currentSection = null;
                rows.Clear();
            }
        }

        return new ExportedSummary([..categories], net ?? throw new InvalidOperationException("No Net Amount found"));
    }

    private static decimal _ToDecimal(object? value) =>
        Math.Round(Convert.ToDecimal(value ?? throw new InvalidOperationException("Expected amount")), 2);
}
