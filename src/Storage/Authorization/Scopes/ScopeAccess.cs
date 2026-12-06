using System;

namespace Altinn.Platform.Storage.Authorization.Scopes;

/// <summary>
/// The API scope level an endpoint requires, given where it gets its instance or application through the
/// authorization service. It is a property of the endpoint, independent of the XACML action the endpoint
/// authorizes with. The scopes that satisfy it depend on the caller and on the app's <c>apiScopes</c>, see
/// <see cref="InstanceScopeAuthorizer"/>.
/// </summary>
public enum ScopeAccess
{
    /// <summary>
    /// The client only reads the instance.
    /// </summary>
    Read,

    /// <summary>
    /// The client changes the instance.
    /// </summary>
    Write,

    /// <summary>
    /// The endpoint has no API scope requirement. The call site says why.
    /// </summary>
    Excluded,
}

/// <summary>
/// Extensions for <see cref="ScopeAccess"/>.
/// </summary>
public static class ScopeAccessExtensions
{
    /// <summary>
    /// The level's name as it appears in scopes, tags and problems: "read" or "write".
    /// <see cref="ScopeAccess.Excluded"/> is never checked, so it has no name.
    /// </summary>
    public static string ToName(this ScopeAccess access) =>
        access switch
        {
            ScopeAccess.Read => "read",
            ScopeAccess.Write => "write",
            _ => throw new ArgumentOutOfRangeException(nameof(access), access, null),
        };
}
