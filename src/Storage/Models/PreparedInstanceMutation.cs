using System;
using System.Collections.Generic;
using System.Text.Json;
using Altinn.Platform.Storage.Interface.Models;

namespace Altinn.Platform.Storage.Models;

/// <summary>
/// A mutation that a caller prepared and that the app that owns the instance commits later, while the instance is
/// still at <paramref name="BaseVersions"/>.
/// </summary>
/// <param name="Id">The prepared mutation's id.</param>
/// <param name="InstanceGuid">The instance the mutation is for.</param>
/// <param name="BaseVersions">The instance's versions when the mutation was prepared.</param>
/// <param name="PreparedBy">The caller who prepared it, as <c>ClaimsPrincipalExtensions.GetCallerKey</c> names it.</param>
/// <param name="Plan">What the commit applies.</param>
public sealed record PreparedInstanceMutation(
    Guid Id,
    Guid InstanceGuid,
    StorageVersions BaseVersions,
    string PreparedBy,
    PreparedInstanceMutationPlan Plan
);

/// <summary>
/// The writes, events and post-commit work of a prepared mutation. The data element writes are kept in the shape the
/// aggregate mutation function takes them, so the plan is stored with a format version: a change to this record or to
/// that function's input changes the format, and a commit treats a plan stored in another format as gone, which the
/// app takes as an abandoned prepare.
/// </summary>
/// <param name="CreateElements">The create payload, with the sign document as an unlisted create.</param>
/// <param name="UpdateElements">The update payload.</param>
/// <param name="DeleteElements">The delete payload.</param>
/// <param name="Events">The instance events, attributed to the caller who prepared the mutation.</param>
/// <param name="DataValues">The data values to merge into the instance.</param>
/// <param name="PresentationTexts">The presentation texts to merge into the instance.</param>
/// <param name="LastChangedBy">The caller who prepared the mutation, as the commit records the change.</param>
/// <param name="DeletedDataElementIds">The data elements the commit deletes.</param>
/// <param name="FileScans">The staged content to scan once the commit has made it visible.</param>
public sealed record PreparedInstanceMutationPlan(
    JsonElement? CreateElements,
    JsonElement? UpdateElements,
    JsonElement? DeleteElements,
    IReadOnlyList<InstanceEvent> Events,
    Dictionary<string, string?>? DataValues,
    Dictionary<string, string?>? PresentationTexts,
    string? LastChangedBy,
    IReadOnlyList<Guid> DeletedDataElementIds,
    IReadOnlyList<PreparedFileScan> FileScans
);

/// <summary>
/// Staged content of a prepared mutation that is scanned for malware once committed.
/// </summary>
/// <param name="DataElementId">The data element whose content is scanned.</param>
/// <param name="DataType">The data element's data type.</param>
/// <param name="BlobTimestamp">When the staged blob was written.</param>
public sealed record PreparedFileScan(
    Guid DataElementId,
    string DataType,
    DateTimeOffset BlobTimestamp
);
