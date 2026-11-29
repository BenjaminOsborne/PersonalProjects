using System.Collections.Immutable;
using System.Diagnostics;

namespace AccountProcessor.Core.Services;

/// <summary> Abstraction over where the <see cref="MatchModel"/> is loaded from / written to. Enables tests to supply an in-memory or temp-file model. </summary>
public interface IModelStore
{
    bool CanLoadModel();
    MatchModel LoadModel();
    void WriteModel(MatchModel model);
}

/// <summary> Default store: reads/writes the json file resolved by <see cref="ModelPersistence"/> (or an explicit file path if given). </summary>
public class FileModelStore(string? explicitJsonPath = null) : IModelStore
{
    public bool CanLoadModel() =>
        explicitJsonPath != null ? File.Exists(explicitJsonPath) : ModelPersistence.CanLoadModel();

    public MatchModel LoadModel() =>
        explicitJsonPath != null ? ModelPersistence.LoadModel(explicitJsonPath) : ModelPersistence.LoadModel();

    public void WriteModel(MatchModel model)
    {
        if (explicitJsonPath != null)
        {
            ModelPersistence.WriteModel(model, explicitJsonPath);
        }
        else
        {
            ModelPersistence.WriteModel(model);
        }
    }
}

public static class ModelPersistence
{
    /// <summary> If set, this file path is used for the MatchModel.json (takes precedence over Google Drive locations). Used by tests. </summary>
    public const string ModelPathEnvironmentVariable = "ACCOUNTPROCESSOR_MODEL_PATH";

    public static bool CanLoadModel() =>
        _GetModelJsonFilePath() != null;

    public static MatchModel LoadModel() =>
        _MapToDomainModel(_LoadModel());

    public static MatchModel LoadModel(string jsonPath) =>
        _MapToDomainModel(_LoadModelFrom(jsonPath));

    public static string GetRawJson() =>
        _GetJsonForDisplay(_LoadModel());

    public static string GetRawJsonWithSearchFilter(string search)
    {
        var model = _LoadModel();
        var lowerSearch = search.ToLower();
        var catData = model.Categories
            .Select(c => c.WithFilter(lowerSearch))
            .Where(c => c.IsSuccess)
            .Select(x => x.Result!)
            .ToImmutableArray();
        return _GetJsonForDisplay(new(catData));
    }

    private static string _GetJsonForDisplay(ModelData model) =>
        JsonHelper.Serialise(model, writeIndented: true);

    private static ModelData _LoadModel()
    {
        var jsonPath = _GetModelJsonFilePath() ?? throw new ApplicationException("Could not find MathModel.json");
        return _LoadModelFrom(jsonPath);
    }

    private static ModelData _LoadModelFrom(string jsonPath) =>
        JsonHelper.Deserialise<ModelData>(File.ReadAllText(jsonPath))
        ?? throw new ApplicationException("Could not initialise model from json file");

    public static void WriteModel(MatchModel model) =>
        WriteModel(model, _GetModelJsonFilePath() ?? throw new ApplicationException("Could not find MathModel.json"));

    public static void WriteModel(MatchModel model, string jsonPath)
    {
        var persistenceData = _MapToPersistence(model);
        var content = JsonHelper.Serialise(persistenceData, writeIndented: true);
        File.WriteAllText(jsonPath, content);
    }

    /// <remarks>
    /// Uses <see cref="ModelPathEnvironmentVariable"/> if set, else loads from GoogleDrive.
    /// Used to use: <see cref="DirectoryHelper.LoadModelFromSourceRepo"/> to load from source repo.
    /// </remarks>
    private static string? _GetModelJsonFilePath()
    {
        var overridePath = Environment.GetEnvironmentVariable(ModelPathEnvironmentVariable);
        if (!overridePath.IsNullOrWhiteSpace())
        {
            return File.Exists(overridePath) ? overridePath : null;
        }
        return DirectoryHelper.LoadModelFromGoogleDrive();
    }

    private static MatchModel _MapToDomainModel(ModelData data)
    {
        var categoryMap = CategoryHeader.AllValues.ToImmutableDictionary(x => x.Name);
        return new MatchModel(data.Categories
            .ToImmutableArray(c =>
            {
                var category = categoryMap[c.CategoryName];
                var sections = c.Sections
                    .Select((s, nx) => new SectionMatches(
                        new SectionHeader(nx, s.SectionName, category, s.Month),
                        s.Matches.ToImmutableArray(m =>
                            new Match(m.CreatedAt, m.Pattern, m.OverrideDescription, m.ExactDate, m.Source)
                        )))
                    .ToImmutableArray();
                return new Category(category, sections);
            }));
    }

    private static ModelData _MapToPersistence(MatchModel model) =>
        new (model.Categories
            .OrderBy(x => x.Header.Order)
            .ToImmutableArray(c =>
                new CategoryData(
                    c.Header.Name,
                    c.Sections
                        .OrderBy(s => s.Section.Month.HasValue) //Permanent sections (Month is null) first
                        .ThenBy(s => s.Section.Order) //Then keep order of creation (NOT by alphabet)
                        .ToImmutableArray(s => new SectionMatchData(
                            s.Section.Name,
                            s.Section.Month,
                            s.Matches
                                .OrderBy(m => m.GetOrderKey())
                                .ToImmutableArray(m => new MatchData(
                                    m.CreatedAt,
                                    m.Pattern,
                                    m.OverrideDescription,
                                    m.ExactDate,
                                    m.Source))
                        )))));

    private record ModelData(ImmutableArray<CategoryData> Categories);

    /// <summary> Relates to the fixed set of <see cref="CategoryHeader"/>s </summary>
    private record CategoryData(string CategoryName, ImmutableArray<SectionMatchData> Sections)
    {
        public WrappedResult<CategoryData> WithFilter(string lowerSearch)
        {
            if (_DoesMatch(CategoryName, lowerSearch))
            {
                return WrappedResult.Create(this);
            }
            var filtered = Sections
                    .Select(x => x.WithFilter(lowerSearch))
                    .Where(x => x.IsSuccess)
                    .Select(x => x.Result!)
                    .ToImmutableArray();
            return filtered.Any()
                ? WrappedResult.Create(this with { Sections = filtered })
                : WrappedResult.Fail<CategoryData>("No Matches");
        }
    }

    private record SectionMatchData(string SectionName, DateOnly? Month, ImmutableArray<MatchData> Matches)
    {
        public WrappedResult<SectionMatchData> WithFilter(string search)
        {
            if (_DoesMatch(SectionName, search))
            {
                return WrappedResult.Create(this);
            }

            var matches = Matches
                .Where(x => x.DoesMatch(search))
                .ToImmutableArray();
            return matches.Any()
                ? WrappedResult.Create(this with { Matches = matches })
                : WrappedResult.Fail<SectionMatchData>("No Matches");
        }
    }

    /// <param name="Source"> Where the match was created, e.g. <see cref="MatchSources.Slack"/>. Null (and omitted from the file, to keep it small) when created in the app. </param>
    private record MatchData(
        DateTime? CreatedAt,
        string Pattern,
        string? OverrideDescription,
        DateOnly? ExactDate,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Source = null)
    {
        public bool DoesMatch(string search) =>
            _DoesMatch(Pattern, search) ||
            _DoesMatch(OverrideDescription, search);
    }

    private static bool _DoesMatch(string? data, string lowerSearch) =>
        data != null && data.ToLower().Contains(lowerSearch);
}

public static class DirectoryHelper
{
    /// <summary> Picks from: [drive]\My Drive\Finances\Accounting\AccountProcessor. Tries multiple locations. </summary>
    public static string? LoadModelFromGoogleDrive() =>
        new[]
            {
                Path.Combine("D:", "My Drive"), //When streaming from virtual "D"
                Path.Combine("G:", "My Drive"), //When streaming from virtual "G"
                Path.Combine("C:", "Users", "Ben", "GoogleDrive") //When mirroring to specific folder
            }
        .Select(root => new DirectoryInfo(root))
        .Select(dir => Path.Combine(dir.FullName, "Finances", "Accounting", "AccountProcessor"))
        .Concat([Path.Combine("C:", "Users", "User", "Documents")]) //Custom additional location
        .Select(dir =>
        {
            var jsonPath = Path.Combine(dir, "MatchModel.json");
            return File.Exists(jsonPath)
                ? jsonPath
                : null;
        })
        .FirstOrDefault(x => x != null);

    /// <summary> Legacy: When MatchModel.json used to be stored in source repo </summary>
    /// <remarks> Searches from current process path (running in "bin") up to the source directory, then down to a known path in source control. </remarks>
    public static string? LoadModelFromSourceRepo()
    {
        var processPath = Process.GetCurrentProcess().MainModule!.FileName;
        var dirPath = new FileInfo(processPath).Directory!.FullName;
        var dirInfo = new DirectoryInfo(dirPath);
        while (dirInfo.Name != "CSharp")
        {
            dirInfo = dirInfo.Parent!;
        }
        var jsonPath = Path.Combine(dirInfo.FullName, "AccountProcessor", "AccountProcessor", "Components", "Services", "MatchModel.json");
        return File.Exists(jsonPath)
            ? jsonPath
            : null;
    }
}