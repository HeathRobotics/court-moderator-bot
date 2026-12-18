namespace CourtModerator.Api.Facts;

/// <summary>The four topics the case record keeps facts about (exact strings).</summary>
public static class FactTopics
{
    public const string ChildSupport = "child_support";
    public const string Alimony = "alimony";
    public const string WorkSchedule = "work_schedule";
    public const string CustodySchedule = "custody_schedule";

    public static readonly IReadOnlyList<string> All = [ChildSupport, Alimony, WorkSchedule, CustodySchedule];

    /// <summary>Topics where an agreement may make the recipient of the message the fact's subject.</summary>
    public static readonly IReadOnlyList<string> AgreementTopics = [CustodySchedule, ChildSupport, Alimony];
}

/// <summary>Fact states; facts are never deleted.</summary>
public static class FactStates
{
    public const string Current = "current";
    public const string Superseded = "superseded";
    public const string Unsettled = "unsettled";
}

/// <summary>Fact kinds. Proposals and questions never become facts.</summary>
public static class FactKinds
{
    public const string Statement = "statement";
    public const string Agreement = "agreement";
    public const string Claim = "claim";

    public static readonly IReadOnlyList<string> All = [Statement, Agreement, Claim];
}
