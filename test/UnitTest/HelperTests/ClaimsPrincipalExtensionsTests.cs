#nullable disable

using System;
using System.Security.Claims;
using System.Text.Json;
using Altinn.AccessManagement.Core.Models;
using Altinn.Platform.Storage.Helpers;
using Altinn.Platform.Storage.Interface.Models;
using AltinnCore.Authentication.Constants;
using Xunit;

namespace Altinn.Platform.Storage.UnitTest.HelperTests;

public class ClaimsPrincipalExtensionsTests
{
    [Fact]
    public void TryParseAuthenticationLevel_ReturnsFalseWhenParseFails()
    {
        // Arrange
        ClaimsIdentity identity = new();
        ClaimsPrincipal principal = new();
        principal.AddIdentity(identity);

        // Act
        bool result = principal.TryParseAuthenticationLevel(out int authenticationLevel);

        // Assert
        Assert.False(result);
        Assert.Equal(0, authenticationLevel);
    }

    [Fact]
    public void TryParseAuthenticationLevel_ReturnsTrueWhenParseSucceeds()
    {
        // Arrange
        Claim authenticationLevelClaim = new(AltinnCoreClaimTypes.AuthenticationLevel, "3");

        ClaimsIdentity identity = new();
        identity.AddClaim(authenticationLevelClaim);

        ClaimsPrincipal principal = new();
        principal.AddIdentity(identity);

        // Act
        bool result = principal.TryParseAuthenticationLevel(out int authenticationLevel);

        // Assert
        Assert.True(result);
        Assert.Equal(3, authenticationLevel);
    }

    [Theory]
    [InlineData("user", "user:1337")]
    [InlineData("systemuser", "systemuser:8d7e6f1c-2b3a-4c5d-9e8f-7a6b5c4d3e2f")]
    [InlineData("org", "org:991825827")]
    [InlineData("anonymous", null)]
    public void GetCallerKey_TellsUsersSystemUsersAndOrganisationsApart(string caller, string key)
    {
        Assert.Equal(key, Principal(caller).GetCallerKey());
    }

    [Theory]
    [InlineData("user", "1337", null, true)]
    [InlineData("user", "1338", null, false)]
    [InlineData("user", "1337", "8d7e6f1c-2b3a-4c5d-9e8f-7a6b5c4d3e2f", false)]
    [InlineData("systemuser", null, "8d7e6f1c-2b3a-4c5d-9e8f-7a6b5c4d3e2f", true)]
    [InlineData("systemuser", "", "8d7e6f1c-2b3a-4c5d-9e8f-7a6b5c4d3e2f", true)]
    [InlineData("systemuser", null, "00000000-0000-0000-0000-000000000001", false)]
    [InlineData("systemuser", "1337", "8d7e6f1c-2b3a-4c5d-9e8f-7a6b5c4d3e2f", false)]
    [InlineData("org", null, null, false)]
    [InlineData("anonymous", null, null, false)]
    public void IsSignee_IsTrueOnlyForTheCallersOwnUserOrSystemUser(
        string caller,
        string userId,
        string systemUserId,
        bool isSignee
    )
    {
        Signee signee = new()
        {
            UserId = userId,
            SystemUserId = systemUserId is null ? null : Guid.Parse(systemUserId),
        };

        Assert.Equal(isSignee, Principal(caller).IsSignee(signee));
    }

    private static ClaimsPrincipal Principal(string caller)
    {
        ClaimsIdentity identity = new("test");
        switch (caller)
        {
            case "user":
                identity.AddClaim(new Claim(AltinnCoreClaimTypes.UserId, "1337"));
                break;
            case "systemuser":
                identity.AddClaim(
                    new Claim(
                        "authorization_details",
                        JsonSerializer.Serialize(
                            new SystemUserClaim
                            {
                                Systemuser_id = ["8d7e6f1c-2b3a-4c5d-9e8f-7a6b5c4d3e2f"],
                                Systemuser_org = new OrgClaim { ID = "0192:910000001" },
                                System_id = "the_matrix",
                            }
                        )
                    )
                );
                break;
            case "org":
                identity.AddClaim(new Claim(AltinnCoreClaimTypes.Org, "ttd"));
                identity.AddClaim(new Claim(AltinnCoreClaimTypes.OrgNumber, "991825827"));
                break;
        }

        return new ClaimsPrincipal(identity);
    }
}
