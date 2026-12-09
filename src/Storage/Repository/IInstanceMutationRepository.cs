#nullable disable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Altinn.Platform.Storage.Interface.Models;
using Altinn.Platform.Storage.Models;

namespace Altinn.Platform.Storage.Repository;

/// <summary>
/// Commits a batch of Storage-visible mutations for one instance.
/// </summary>
public interface IInstanceMutationRepository
{
    /// <summary>
    /// Finds the mutation that Storage committed with this idempotency key, and returns its stored result.
    /// </summary>
    /// <param name="snapshot">The instance that the caller read. If the snapshot is older than the mutation,
    /// the method reads the instance again.</param>
    /// <param name="expectedInstanceVersion">The instance version from
    /// <c>If-Instance-Version-Match</c>.</param>
    /// <param name="idempotencyKey">The idempotency key.</param>
    /// <param name="cancellationToken">CancellationToken</param>
    /// <returns>The stored result, or null if no mutation is committed with this key.</returns>
    /// <exception cref="IdempotencyKeyInstanceMismatchException">The key is for a different instance.</exception>
    /// <exception cref="InstanceNotFoundException">The instance is not found.</exception>
    /// <exception cref="InstanceVersionMismatchException">The mutation did not start at the expected version,
    /// or the instance version is not the version that the mutation produced.</exception>
    Task<InstanceMutationApplyResult> FindCommittedMutation(
        InstanceInternal snapshot,
        int expectedInstanceVersion,
        Guid idempotencyKey,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Deletes aggregate mutation idempotency records created before the supplied timestamp, and prepared mutations
    /// that have expired.
    /// </summary>
    Task<int> DeleteExpiredMutationRecords(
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

    /// <summary>
    /// Checks the data element writes, instance updates and events of <paramref name="mutation"/> as <see cref="Apply"/>
    /// would apply them, without applying them, and stores them as a prepared mutation for a later commit at the
    /// mutation's expected versions. Nothing becomes visible on the instance.
    /// </summary>
    /// <returns>The instance as the commit would leave it, and the ids of the mutation's listed creates.</returns>
    Task<InstanceMutationApplyResult> Prepare(
        Guid instanceGuid,
        long instanceInternalId,
        Guid preparedMutationId,
        string preparedBy,
        DateTime expires,
        InstanceMutationCommit mutation,
        IReadOnlyList<PreparedFileScan> fileScans,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Reads a prepared mutation of the instance, expired or not.
    /// </summary>
    /// <returns>The prepared mutation, or null when the instance has none with the id, or has one stored in another
    /// plan format.</returns>
    Task<PreparedInstanceMutation> ReadPrepared(
        Guid instanceGuid,
        Guid preparedMutationId,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Deletes a prepared mutation of the instance, if it has one with the id.
    /// </summary>
    Task DeletePrepared(
        Guid instanceGuid,
        Guid preparedMutationId,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Applies <paramref name="prepared"/>'s plan, with <paramref name="claimedProcess"/> as the instance's process when
    /// it is not null, in one database transaction at the versions the plan was prepared at, as <see cref="Apply"/>
    /// does, and removes the prepared mutation. The writes are recorded as the preparer's.
    /// </summary>
    /// <exception cref="PreparedInstanceMutationNotFoundException">The prepared mutation is gone.</exception>
    /// <exception cref="PreparedInstanceMutationExpiredException">The prepared mutation has expired.</exception>
    Task<InstanceMutationApplyResult> CommitPrepared(
        InstanceInternal instance,
        PreparedInstanceMutation prepared,
        ProcessState claimedProcess,
        Guid? idempotencyKey,
        CancellationToken cancellationToken = default
    );
}
