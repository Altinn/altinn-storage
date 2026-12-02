using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Altinn.Platform.Storage.Authorization;
using Altinn.Platform.Storage.Authorization.Scopes;
using Altinn.Platform.Storage.Controllers;
using Altinn.Platform.Storage.Repository;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Xunit;

namespace Altinn.Platform.Storage.UnitTest.Authorization.Scopes;

public class ScopeAttributeTests
{
    /// <summary>
    /// The controllers whose endpoints concern instances, so each must declare its API scope requirement:
    /// every controller that takes the authorization service or the scope authorizer.
    /// </summary>
    private static readonly Type[] _instanceControllers =
    [
        .. ControllersTaking(typeof(IAuthorization), typeof(IInstanceScopeAuthorizer))
            .OrderBy(type => type.Name, StringComparer.Ordinal),
    ];

    /// <summary>
    /// Controllers that may load instances from the repository instead of through the authorization
    /// service: they are not called with end user or app tokens on behalf of a party.
    /// </summary>
    private static readonly Type[] _instanceRepositoryExceptions =
    [
        typeof(CleanupController),
        typeof(ContentOnDemandController),
        typeof(StudioInstancesController),
        typeof(MigrationController),
    ];

    /// <summary>
    /// Controllers that may search instances through the query repository, which does not authorize the
    /// instances it returns. Their search endpoints authorize the caller themselves: instance search filters
    /// the results, and messagebox search is limited to the sync adapter.
    /// </summary>
    private static readonly Type[] _instanceQueryRepositoryUsers =
    [
        typeof(InstancesController),
        typeof(MessageBoxInstancesController),
    ];

    /// <summary>
    /// Controllers that may change instances through the write repository. It cannot load instances, so
    /// they still get each instance through the authorization service before changing it.
    /// </summary>
    private static readonly Type[] _instanceWriteRepositoryUsers =
    [
        typeof(InstancesController),
        typeof(ProcessController),
        typeof(MessageBoxInstancesController),
    ];

    /// <summary>
    /// Each instance repository and the controllers that may take it.
    /// </summary>
    private static readonly Dictionary<
        string,
        (Type Repository, Type[] Controllers)
    > _repositoryUsers = new()
    {
        [nameof(IInstanceRepository)] = (
            typeof(IInstanceRepository),
            _instanceRepositoryExceptions
        ),
        [nameof(IInstanceQueryRepository)] = (
            typeof(IInstanceQueryRepository),
            _instanceQueryRepositoryUsers
        ),
        [nameof(IInstanceWriteRepository)] = (
            typeof(IInstanceWriteRepository),
            _instanceWriteRepositoryUsers
        ),
    };

    public static TheoryData<string> Repositories() => new(_repositoryUsers.Keys);

    public static TheoryData<string> InstanceActions()
    {
        TheoryData<string> data = new();
        foreach (MethodInfo action in GetInstanceActions())
        {
            data.Add($"{action.DeclaringType!.Name}.{action.Name}");
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(InstanceActions))]
    public void InstanceAction_DeclaresExactlyOneScopeRequirement(string actionName)
    {
        MethodInfo action = GetInstanceActions()
            .Single(a => $"{a.DeclaringType!.Name}.{a.Name}" == actionName);

        int declarations =
            action.GetCustomAttributes<InstanceScopeAccessAttribute>().Count()
            + action.GetCustomAttributes<RequireScopeAttribute>().Count()
            + action.GetCustomAttributes<ExcludeFromScopeCheckAttribute>().Count();

        Assert.True(
            declarations == 1,
            $"{actionName} must have exactly one of [InstanceScopeAccess], [RequireScope] and [ExcludeFromScopeCheck], but has {declarations}."
        );
    }

    [Fact]
    public async Task InstanceActions_ScopeRequirements()
    {
        SortedDictionary<string, string> requirements = new(StringComparer.Ordinal);
        foreach (MethodInfo action in GetInstanceActions())
        {
            requirements[$"{action.DeclaringType!.Name}.{action.Name}"] = Describe(action);
        }

        await VerifyXunit.Verifier.Verify(requirements);
    }

    [Theory]
    [MemberData(nameof(Repositories))]
    public void InstanceRepository_IsTakenByTheListedControllersOnly(string repository)
    {
        (Type repositoryType, Type[] controllers) = _repositoryUsers[repository];

        Assert.Equal(
            controllers.Select(type => type.Name).Order(StringComparer.Ordinal),
            ControllersTaking(repositoryType)
                .Select(type => type.Name)
                .Order(StringComparer.Ordinal)
        );
    }

    private static IEnumerable<Type> ControllersTaking(params Type[] dependencies) =>
        typeof(InstancesController)
            .Assembly.GetTypes()
            .Where(type => typeof(ControllerBase).IsAssignableFrom(type) && !type.IsAbstract)
            .Where(type =>
                type.GetConstructors()
                    .SelectMany(constructor => constructor.GetParameters())
                    .Any(parameter => dependencies.Contains(parameter.ParameterType))
            );

    private static IEnumerable<MethodInfo> GetInstanceActions() =>
        _instanceControllers.SelectMany(controller =>
            controller
                .GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
                .Where(method => method.GetCustomAttributes<HttpMethodAttribute>().Any())
        );

    private static string Describe(MethodInfo action)
    {
        if (action.GetCustomAttribute<InstanceScopeAccessAttribute>() is { } instanceScope)
        {
            return instanceScope.Access.ToString();
        }

        if (action.GetCustomAttribute<RequireScopeAttribute>() is { } fixedScope)
        {
            return $"{fixedScope.Scope} ({fixedScope.Access})";
        }

        return action.GetCustomAttribute<ExcludeFromScopeCheckAttribute>() is { } excluded
            ? $"excluded: {excluded.Reason}"
            : "missing";
    }
}
