namespace Altinn.Platform.Storage.Authorization.Scopes;

/// <summary>
/// A scope decision and whether it is enforced.
/// </summary>
/// <param name="Outcome">What the check found.</param>
/// <param name="Access">The scope level the endpoint requires.</param>
/// <param name="Enforced">
/// Whether a missing scope refuses the request. When it does not, the decision is only recorded and logged.
/// </param>
public readonly record struct ScopeDecision(
    ScopeCheckOutcome Outcome,
    ScopeAccess Access,
    bool Enforced
)
{
    /// <summary>
    /// Whether the token lacks the required scope.
    /// </summary>
    public bool IsMissing =>
        Outcome is ScopeCheckOutcome.MissingBuiltIn or ScopeCheckOutcome.MissingApp;

    /// <summary>
    /// Whether the request is refused.
    /// </summary>
    public bool Refuses => IsMissing && Enforced;

    /// <summary>
    /// The value of the <c>scope_check</c> tag.
    /// </summary>
    public string OutcomeTag =>
        Outcome switch
        {
            ScopeCheckOutcome.Ok => "ok",
            ScopeCheckOutcome.OkServiceOwnerBuiltIn => "ok_serviceowner_builtin",
            ScopeCheckOutcome.OkServiceOwnerApp => "ok_serviceowner_app",
            ScopeCheckOutcome.SyncAdapter => "sync_adapter",
            ScopeCheckOutcome.MissingBuiltIn => "missing_builtin",
            ScopeCheckOutcome.MissingApp => "missing_app",
            _ => "unknown",
        };

    /// <summary>
    /// The value of the <c>scope_access</c> tag.
    /// </summary>
    public string AccessTag => Access == ScopeAccess.Read ? "read" : "write";
}
