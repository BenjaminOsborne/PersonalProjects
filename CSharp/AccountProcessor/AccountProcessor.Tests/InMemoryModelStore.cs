using System.Collections.Immutable;
using AccountProcessor.Core.Services;

namespace AccountProcessor.Tests;

/// <summary> In-memory <see cref="IModelStore"/> for unit tests. Records each write so persistence can be asserted. </summary>
public class InMemoryModelStore(MatchModel? model) : IModelStore
{
    public MatchModel? Model { get; private set; } = model;

    public int WriteCount { get; private set; }

    public bool CanLoadModel() => Model != null;

    public MatchModel LoadModel() => Model ?? throw new InvalidOperationException("No model");

    public void WriteModel(MatchModel model)
    {
        Model = model;
        WriteCount++;
    }
}

/// <summary> Fluent helpers to build a <see cref="MatchModel"/> in tests </summary>
public static class TestModelBuilder
{
    public static MatchModel Model(params Category[] categories) => new([..categories]);

    public static Category Category(CategoryHeader header, params SectionMatches[] sections) => new(header, [..sections]);

    public static SectionMatches Section(CategoryHeader parent, int order, string name, DateOnly? month = null, params Match[] matches) =>
        new(new SectionHeader(order, name, parent, month), [..matches.OrderBy(m => m.GetOrderKey())]);

    public static Match Pattern(string pattern, string? overrideDescription = null, DateTime? createdAt = null) =>
        new(createdAt, pattern, overrideDescription, exactDate: null);

    public static Match Once(string pattern, DateOnly date, string? overrideDescription = null) =>
        new(createdAt: null, pattern, overrideDescription, exactDate: date);

    public static SectionHeader FindSection(this MatchModel model, string name, DateOnly? month = null) =>
        model.Categories
            .SelectMany(c => c.Sections)
            .Single(s => s.Section.Name == name && s.Section.Month == month)
            .Section;

    public static ImmutableArray<Match> MatchesFor(this MatchModel model, string sectionName) =>
        model.Categories
            .SelectMany(c => c.Sections)
            .Single(s => s.Section.Name == sectionName)
            .Matches;
}
