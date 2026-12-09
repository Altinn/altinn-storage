using System.Collections.Generic;

namespace Altinn.Platform.Storage.Models;

/// <summary>
/// A sign document staged for an aggregate instance mutation to commit.
/// </summary>
/// <param name="Staged">The staged sign document, created by the signee.</param>
/// <param name="ReplacedSignDocuments">The signee's earlier sign documents of the same data type, which the
/// mutation deletes.</param>
public sealed record PreparedSignDocument(
    StagedDataElementBlob Staged,
    IReadOnlyList<DataElementInternal> ReplacedSignDocuments
);
