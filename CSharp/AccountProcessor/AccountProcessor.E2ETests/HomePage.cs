using NUnit.Framework;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace AccountProcessor.E2ETests;

/// <summary> Page object for the Home ("Transactions") page. Selectors rely on data-testid attributes in the razor components. </summary>
public class HomePage(IPage page)
{
    public ILocator Title => page.GetByTestId("app-title");
    public ILocator LastActionResult => page.GetByTestId("last-action-result");
    public ILocator UnMatchedTable => page.GetByTestId("unmatched-table");
    public ILocator MatchedTable => page.GetByTestId("matched-table");

    /// <summary> Data rows only (MudDataGrid renders header/footer rows too) </summary>
    public ILocator UnMatchedRows => UnMatchedTable.Locator("tbody tr").Filter(new() { Has = page.GetByTestId("unmatched-description") });

    /// <summary> Opened MudSelect / MudPopover list </summary>
    private ILocator OpenPopover => page.Locator(".mud-popover-open");

    /// <summary> Loads the page and waits until WebAssembly has taken over from the server pre-render </summary>
    public async Task GotoAndWaitForWasmAsync()
    {
        await page.GotoAsync("/");
        await Expect(Title).ToContainTextAsync("[WASM]");
    }

    public async Task UploadCoopCsvAsync(string csvPath)
    {
        await _SelectFromMudSelectAsync(page.GetByTestId("account-type-select"), "Coop Bank");

        //Converting triggers a download of the extracted file, then auto-loads transactions & switches to Categorise tab
        var upload = page.GetByTestId("account-file-upload").Locator("input[type=file]");
        await page.RunAndWaitForDownloadAsync(() => upload.SetInputFilesAsync(csvPath));
        await Expect(page.GetByRole(AriaRole.Tab, new() { Name = "Categorise" })).ToHaveAttributeAsync("aria-selected", "true");
    }

    public ILocator UnMatchedRow(string description) =>
        UnMatchedRows.Filter(new()
        {
            Has = page.GetByTestId("unmatched-description").GetByText(description, new() { Exact = true })
        });

    public ILocator MatchedRow(string description) =>
        MatchedTable.Locator("tbody tr").Filter(new()
        {
            Has = page.GetByRole(AriaRole.Cell, new() { Name = description, Exact = true })
        });

    public async Task AddMatchAsync(Tests.Shared.NewMatch match)
    {
        var row = UnMatchedRow(match.TransactionDescription);
        await Expect(row).ToHaveCountAsync(1);

        await _SelectFromMudSelectAsync(row.GetByTestId("unmatched-section"), match.SectionDisplay);
        await _FillMudTextFieldAsync(row.GetByTestId("unmatched-match-on"), match.MatchOn);
        await _FillMudTextFieldAsync(row.GetByTestId("unmatched-override-description"), match.OverrideDescription);
        await _InputWithin(row.GetByTestId("unmatched-once"), "[@type='checkbox']").SetCheckedAsync(match.Once);

        await row.GetByTestId("unmatched-create").ClickAsync();

        await Expect(LastActionResult).ToHaveTextAsync("Success!");
        await Expect(row).ToHaveCountAsync(0);
    }

    public async Task<byte[]> ExportCategorisedAsync()
    {
        await page.GetByRole(AriaRole.Tab, new() { Name = "File Actions" }).ClickAsync();
        var download = await page.RunAndWaitForDownloadAsync(() => page.GetByTestId("export-categorised").ClickAsync());
        Assert.That(download.SuggestedFilename, Is.EqualTo("CategorisedTransactions_2026-10.xlsx"));

        var path = await download.PathAsync();
        return await File.ReadAllBytesAsync(path);
    }

    private async Task _SelectFromMudSelectAsync(ILocator selectOrWrapper, string itemText)
    {
        await selectOrWrapper.Locator("xpath=descendant-or-self::*[@role='combobox']").First.ClickAsync();
        await OpenPopover.GetByText(itemText, new() { Exact = true }).First.ClickAsync();
        await Expect(OpenPopover).ToHaveCountAsync(0);
    }

    private static async Task _FillMudTextFieldAsync(ILocator field, string value)
    {
        var input = _InputWithin(field);
        await input.FillAsync(value);
        await input.PressAsync("Tab"); //MudTextField binds on change (blur)
    }

    /// <summary> MudBlazor may put the data-testid on the input itself or on a wrapper, depending on component </summary>
    private static ILocator _InputWithin(ILocator element, string xpathInputPredicate = "") =>
        element.Locator($"xpath=descendant-or-self::input{xpathInputPredicate}").First;
}
