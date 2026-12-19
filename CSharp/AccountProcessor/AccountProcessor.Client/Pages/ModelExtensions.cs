using AccountProcessor.Core.Services;
using System.Collections.Immutable;

namespace AccountProcessor.Client.Pages;

public static class ModelExtensions
{
    public static ImmutableArray<SectionSelectorRow> GetTopSuggestions(this IEnumerable<SectionSelectorRow> allRows) =>
        RecentSections.Top(allRows, x => x.LastUsed);

    public static SectionSelectorRow? TryFindMatch(this IEnumerable<SectionSelectorRow> selectorOptions, SectionHeader section) =>
        selectorOptions.FirstOrDefault(s => s.Header.AreSame(section));
}