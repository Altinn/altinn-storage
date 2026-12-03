#nullable disable

using System;
using System.Threading;
using System.Threading.Tasks;
using Altinn.Platform.Storage.Models;

namespace Altinn.Platform.Storage.Repository;

/// <summary>
/// Commits a batch of Storage-visible mutations for one instance.
/// </summary>
public interface IInstanceMutationRepository
{
    /// <summary>
    /// Admits a replay when an idempotent aggregate mutation has already been committed under the key.
    /// Returns the replayed result, null when no mutation is committed under the key, or throws when
    /// the mutation under the key belongs to another instance or another expected version, or the
    /// instance has moved past the version that mutation produced or no longer exists.
    /// </summary>
    /// <param name="snapshot">The instance as the caller read it, with its data elements. The replay
    /// returns it when it is at the produced version.</param>
    /// <param name="expectedInstanceVersion">The instance version the caller expects the mutation to
    /// have been committed on.</param>
    /// <param name="idempotencyKey">The idempotency key.</param>
    /// <param name="cancellationToken">CancellationToken</param>
    Task<InstanceMutationApplyResult> TryReplayAdmission(
        InstanceInternal snapshot,
        int expectedInstanceVersion,
        Guid idempotencyKey,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Deletes aggregate mutation idempotency records created before the supplied timestamp.
    /// </summary>
    Task<int> DeleteIdempotencyRecordsCreatedBefore(
        DateTime createdBeforeUtc,
        int batchSize = 10_000,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Applies the mutations in one database transaction.
    /// </summary>
    Task<InstanceMutationApplyResult> Apply(
        Guid instanceGuid,
        long instanceInternalId,
        InstanceMutationCommit mutation,
        CancellationToken cancellationToken = default
    );
}
