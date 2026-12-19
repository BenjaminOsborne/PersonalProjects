using System.Collections.Immutable;
using AccountProcessor.Core.Services;

namespace AccountProcessor.Core.Wallet;

/// <summary> A section that can be picked for a Wallet payment. <see cref="Value"/> is a stable key safe to round-trip through Slack. </summary>
/// <param name="LastUsed"> When a rule for the section was last created (as the app's "recently used" list), null if never </param>
public record WalletSectionOption(string Value, string Label, SectionHeader Section, DateTime? LastUsed = null)
{
    public static string KeyFor(SectionHeader section) =>
        KeyFor(section.Parent.Name, section.Name, section.Month?.ToString("yyyy-MM"));

    /// <param name="month"> "yyyy-MM" for month-specific sections, else null </param>
    public static string KeyFor(string? categoryName, string sectionName, string? month) =>
        $"{categoryName}|{sectionName}|{month ?? ""}";

    public static string LabelFor(SectionHeader section) =>
        section.Month.HasValue
            ? $"{section.Parent.Name}: {section.Name} ({section.Month:MMM yy})"
            : $"{section.Parent.Name}: {section.Name}";
}

public abstract record WalletEvaluation
{
    /// <summary> An existing rule matches the Wallet title </summary>
    public record Matched(SectionHeader Section, Match Match) : WalletEvaluation;

    /// <summary> No rule matches. <see cref="Suggestion"/> set if a previous one-off match did. </summary>
    public record Unmatched(SuggestedMatch? Suggestion) : WalletEvaluation;
}

/// <summary> What the user entered in Slack </summary>
public record WalletPick(string? SectionValue, string? MatchOn, string? Description, bool OnceOnly);

/// <summary> A validated pick. <see cref="RuleAdded"/> if a permanent match was written to the model. </summary>
public record WalletPickResult(SectionHeader Section, string MatchOn, string? Description, bool OnceOnly, bool RuleAdded);

/// <summary> Field-level validation errors, keyed by <see cref="WalletPickField"/> </summary>
public record WalletPickErrors(ImmutableDictionary<WalletPickField, string> Errors);

public enum WalletPickField
{
    Section,
    MatchOn,
    Description
}

public interface IWalletMatchService
{
    bool CanCategorise();
    WalletEvaluation Evaluate(WalletNotification notification);
    ImmutableArray<WalletSectionOption> GetSectionOptions(DateOnly month);
    /// <param name="previous"> The record before this pick (e.g. when using "Change…"): a permanent rule it added is replaced </param>
    OneOf<WalletPickResult, WalletPickErrors> ApplyPick(WalletNotification notification, WalletPick pick, WalletMatchRecord? previous = null);
    /// <summary> "Ignore" (e.g. a work expense card): nothing is written to the model, but a permanent rule a previous pick added from Slack is removed </summary>
    void ApplyIgnore(WalletNotification notification, WalletMatchRecord? previous);
}

/// <summary> Runs Wallet payments through the existing categorisation rules. Scoped (like <see cref="ITransactionCategoriser"/>). </summary>
public class WalletMatchService(ITransactionCategoriser categoriser) : IWalletMatchService
{
    /// <summary> Slack static select menus allow at most 100 options </summary>
    public const int MaxOptions = 100;

    public bool CanCategorise() => categoriser.CanCategoriseTransactions();

    public WalletEvaluation Evaluate(WalletNotification notification)
    {
        var transaction = notification.ToTransaction();
        var result = categoriser.Categorise(new CategoriseRequest([transaction], notification.Month));
        if (result.Matched.FirstOrDefault() is { } matched)
        {
            return new WalletEvaluation.Matched(matched.SectionMatch.Section, matched.SectionMatch.Match);
        }
        return new WalletEvaluation.Unmatched(result.UnMatched.FirstOrDefault()?.SuggestedMatch);
    }

    public ImmutableArray<WalletSectionOption> GetSectionOptions(DateOnly month)
    {
        var data = categoriser.GetSelectorData(month.TrimToMonth());
        return (data.Sections ?? [])
            .Select(s => new WalletSectionOption(WalletSectionOption.KeyFor(s.Header), WalletSectionOption.LabelFor(s.Header), s.Header, s.LastUsed))
            .Take(MaxOptions)
            .ToImmutableArray();
    }

    public OneOf<WalletPickResult, WalletPickErrors> ApplyPick(WalletNotification notification, WalletPick pick, WalletMatchRecord? previous = null)
    {
        var errors = ImmutableDictionary.CreateBuilder<WalletPickField, string>();

        var section = GetSectionOptions(notification.Month)
            .FirstOrDefault(o => o.Value == pick.SectionValue)?
            .Section;
        if (section == null)
        {
            errors[WalletPickField.Section] = "Pick a section";
        }

        var matchOn = pick.MatchOn.IsNullOrWhiteSpace() ? notification.Merchant : pick.MatchOn!.Trim();
        var description = pick.Description.IsNullOrWhiteSpace() ? null : pick.Description!.Trim();

        var patternValid = Match.GetIsValidResult(matchOn, null);
        if (!patternValid.IsSuccess)
        {
            errors[WalletPickField.MatchOn] = patternValid.Error!;
        }
        else if (new Match(null, matchOn, null, null).Matches(notification.ToTransaction()) != Services.MatchType.MatchExact)
        {
            errors[WalletPickField.MatchOn] = $"Does not match \"{notification.Merchant}\" (use * as a wildcard)";
        }

        if (description != null && Match.GetIsValidResult(matchOn, description) is { IsSuccess: false } descValid && patternValid.IsSuccess)
        {
            errors[WalletPickField.Description] = descValid.Error!;
        }

        if (errors.Count > 0)
        {
            return new WalletPickErrors(errors.ToImmutable());
        }

        //Validated: now replace any rule this payment previously added from Slack
        _DeletePreviousSlackRule(notification, previous);

        if (!pick.OnceOnly)
        {
            //Permanent rule: safe to write now, as it does not depend on the bank's transaction date
            var applied = categoriser.ApplyMatch(new MatchRequest(notification.ToTransaction(), section!, matchOn, description, Source: MatchSources.Slack));
            if (!applied.IsSuccess)
            {
                return new WalletPickErrors(ImmutableDictionary<WalletPickField, string>.Empty.Add(WalletPickField.Section, applied.Error!));
            }
        }
        //Once-only: recorded in Slack only. Offered as a suggestion on the bank transaction when categorising (its date may differ from the payment date).

        return new WalletPickResult(section!, matchOn, description, pick.OnceOnly, RuleAdded: !pick.OnceOnly);
    }

    public void ApplyIgnore(WalletNotification notification, WalletMatchRecord? previous) =>
        _DeletePreviousSlackRule(notification, previous);

    /// <summary> Only a permanent rule added from Slack is deleted (never an auto-match's rule, or one created in the app) </summary>
    private void _DeletePreviousSlackRule(WalletNotification notification, WalletMatchRecord? previous)
    {
        if (previous is not { IsPicked: true, OnceOnly: false } || previous.AutoMatched == true || previous.MatchOn == null)
        {
            return;
        }
        var section = GetSectionOptions(notification.Month).FirstOrDefault(o => o.Value == previous.PickedSectionKey)?.Section;
        if (section == null)
        {
            return; //Section gone (so its rules are too)
        }
        var previousRule = new Match(null, previous.MatchOn, previous.Description, exactDate: null);
        categoriser.DeleteMatch(new DeleteMatchRequest(section, previousRule, OnlyIfSource: MatchSources.Slack)); //Fails harmlessly if already removed
    }
}

/// <summary> Minimal discriminated union of a success value or an error value </summary>
public readonly record struct OneOf<TSuccess, TError>
{
    private OneOf(TSuccess? success, TError? error, bool isSuccess)
    {
        Success = success;
        Error = error;
        IsSuccess = isSuccess;
    }

    public TSuccess? Success { get; }
    public TError? Error { get; }
    public bool IsSuccess { get; }

    public static implicit operator OneOf<TSuccess, TError>(TSuccess success) => new(success, default, true);
    public static implicit operator OneOf<TSuccess, TError>(TError error) => new(default, error, false);
}
