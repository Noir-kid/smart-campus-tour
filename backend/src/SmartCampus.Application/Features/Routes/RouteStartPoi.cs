using System.Security.Cryptography;
using SmartCampus.Application.Common.Exceptions;
using SmartCampus.Domain.Entities;

namespace SmartCampus.Application.Features.Routes;

/// <summary>
/// ADR-0083: the start of a route is a POI that Technical Staff verified. The route keeps the start as a pose
/// (<c>StartX/StartY/StartYaw</c>, no schema change), and that pose must be exactly the pose of a POI revision on the
/// route's map whose newest result is PASS for its navigation fingerprint. The start POI needs no approved narration,
/// since the robot does not present there, and it may not be one of the route's stops. Save, submit and every recorded
/// test run look the POI up again, so a start POI that later fails, is discarded or retired stops the route from being
/// approved until Staff saves a new revision.
/// </summary>
public static class RouteStartPoi
{
    public const string NotVerifiedCode = "ROUTE_START_POI_NOT_VERIFIED";
    public const string IsStopCode = "ROUTE_START_POI_IS_STOP";

    /// <summary>
    /// The verified POI at this exact pose, preferring one that is not a stop. Throws <see cref="NotVerifiedCode"/> when
    /// there is none and <see cref="IsStopCode"/> when the only verified POI there is one of <paramref name="stopProposalIds"/>.
    /// </summary>
    public static async Task<RoutePoiRevisionEvidence> RequireAsync(IRouteRevisionRepository repo, Guid mapVersionId,
        decimal x, decimal y, decimal yaw, IReadOnlyCollection<Guid> stopProposalIds, CancellationToken ct)
    {
        var verified = await FindVerifiedAsync(repo, mapVersionId, x, y, yaw, ct);
        if (verified.Count == 0)
            throw new ConflictException("Điểm bắt đầu phải là một POI đã được Kỹ thuật kiểm đạt trên bản đồ này. "
                + "Chọn điểm bắt đầu trong danh sách POI đã đạt kiểm chứng.", NotVerifiedCode);
        var start = verified.FirstOrDefault(e => !stopProposalIds.Contains(e.Revision.ProposalId));
        return start ?? throw new ConflictException(
            $"POI {verified[0].Revision.Name} đang là điểm dừng của tuyến nên không làm điểm bắt đầu được. Chọn một POI khác làm điểm bắt đầu.",
            IsStopCode);
    }

    /// <summary>Submit and test-run gate: the revision's start pose must still be a verified POI on its map.</summary>
    public static async Task EnsureStillVerifiedAsync(IRouteRevisionRepository repo, RouteRevision revision, CancellationToken ct)
    {
        if ((await FindVerifiedAsync(repo, revision.MapVersionId, revision.StartX, revision.StartY, revision.StartYaw, ct)).Count == 0)
            throw new ConflictException("Điểm bắt đầu của phiên bản tuyến này không phải POI đang đạt kiểm chứng của Kỹ thuật. "
                + "Lưu phiên bản tuyến mới với điểm bắt đầu là POI đã đạt.", NotVerifiedCode);
    }

    /// <summary>The start POI for a view; null when the pose is not, or no longer, a verified POI.</summary>
    public static async Task<RoutePoiRevisionEvidence?> FindAsync(IRouteRevisionRepository repo, RouteRevision revision, CancellationToken ct) =>
        (await FindVerifiedAsync(repo, revision.MapVersionId, revision.StartX, revision.StartY, revision.StartYaw, ct)).FirstOrDefault();

    private static async Task<IReadOnlyList<RoutePoiRevisionEvidence>> FindVerifiedAsync(IRouteRevisionRepository repo, Guid mapVersionId,
        decimal x, decimal y, decimal yaw, CancellationToken ct)
    {
        var candidates = (await repo.FindPoiEvidenceAtPoseAsync(mapVersionId, x, y, yaw, ct))
            .Where(e => IsEffectivePass(e, mapVersionId)).ToArray();
        if (candidates.Length == 0) return [];
        var unusable = (await repo.FindPoiProposalsAsync(candidates.Select(e => e.Revision.ProposalId).Distinct().ToArray(), ct))
            .Where(p => p.DiscardedAt is not null || p.RetiredAt is not null).Select(p => p.Id).ToHashSet();
        return candidates.Where(e => !unusable.Contains(e.Revision.ProposalId))
            .OrderByDescending(e => e.Revision.RevisionNumber).ToArray();
    }

    private static bool IsEffectivePass(RoutePoiRevisionEvidence evidence, Guid mapVersionId) =>
        evidence.Revision.MapVersionId == mapVersionId && evidence.Verification.MapVersionId == mapVersionId &&
        evidence.Verification.ResultCode == "PASS" &&
        CryptographicOperations.FixedTimeEquals(evidence.Revision.NavigationFingerprint, evidence.Verification.NavigationFingerprint);
}
