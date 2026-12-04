using System.Text.Json;
using FluentValidation;
using MediatR;
using SmartCampus.Application.Common.Abstractions.Messaging;
using SmartCampus.Application.Common.Abstractions.Persistence;
using SmartCampus.Application.Common.Authentication;
using SmartCampus.Application.Common.Exceptions;
using SmartCampus.Application.Features.FallbackVideo;
using SmartCampus.Application.Features.MapPoi;
using SmartCampus.Application.Features.TechnicalEvidence;
using SmartCampus.Domain.Entities;

namespace SmartCampus.Application.Features.Routes;

public sealed record RecordRouteTestRunCommand(Guid ActorUserId, Guid RouteId, Guid RevisionId, RouteRunRequest Request)
    : IRouteMutationCommand<RouteRevisionView>, SmartCampus.Application.Features.StaffNotifications.IStaffNoticeCommand;
public sealed class RecordRouteTestRunValidator : AbstractValidator<RecordRouteTestRunCommand>
{
    public RecordRouteTestRunValidator()
    {
        RuleFor(c => c.RouteId).NotEmpty(); RuleFor(c => c.RevisionId).NotEmpty();
        RuleFor(c => c.Request.RequestId).NotEmpty(); RuleFor(c => c.Request.RobotCode).NotEmpty().MaximumLength(100);
        RuleFor(c => c.Request.ParticipatingStaffUserId).NotEmpty();
        RuleFor(c => c.Request.ResultCode).Must(v => v is "PASS" or "FAIL" or "pass" or "fail" or "Pass" or "Fail");
        RuleFor(c => c.Request.EvidenceNote).NotEmpty().MaximumLength(2000);
        RuleFor(c => c.Request.FailureReason).MaximumLength(1000);
        RuleFor(c => c).Must(c => c.Request.ResultCode.ToUpperInvariant() != "PASS" ||
            c.Request.AllStopsReached && c.Request.SafelyStopped && c.Request.LocalizationPassed)
            .WithMessage("PASS requires all stops reached, localization passed and safe stop observed.");
        RuleFor(c => c).Must(c => c.Request.ResultCode.ToUpperInvariant() != "FAIL" ||
            !string.IsNullOrWhiteSpace(c.Request.FailureReason) &&
            (!c.Request.AllStopsReached || !c.Request.SafelyStopped || !c.Request.LocalizationPassed))
            .WithMessage("FAIL requires a reason and at least one failed route observation.");
    }
}

public sealed class RecordRouteTestRunHandler(IRouteRevisionRepository repo, Tours.TourScheduleSettings schedule,
    CloudinarySettings cloudinary, TimeProvider clock)
    : IRequestHandler<RecordRouteTestRunCommand, RouteRevisionView>
{
    public async Task<RouteRevisionView> Handle(RecordRouteTestRunCommand c, CancellationToken ct)
    {
        var q = c.Request; var result = q.ResultCode.Trim().ToUpperInvariant();
        var photos = TechnicalEvidencePhotos.Normalize(q.EvidencePhotoUrls, cloudinary, c.ActorUserId);
        // The driven order (ADR-0065) and the photos (ADR-0078) join the hash only when sent, so a request without them
        // hashes as it did before.
        var hash = (q.TraversedStopIds is null, photos.Count == 0) switch
        {
            (true, true) => SaveRouteRevisionHandler.Hash(new { c.RouteId, c.RevisionId, q.RobotCode, q.ParticipatingStaffUserId,
                Result = result, q.AllStopsReached, q.SafelyStopped, q.LocalizationPassed,
                q.FailureReason, q.EvidenceNote }),
            (false, true) => SaveRouteRevisionHandler.Hash(new { c.RouteId, c.RevisionId, q.RobotCode, q.ParticipatingStaffUserId,
                Result = result, q.AllStopsReached, q.SafelyStopped, q.LocalizationPassed,
                q.FailureReason, q.EvidenceNote, q.TraversedStopIds }),
            _ => SaveRouteRevisionHandler.Hash(new { c.RouteId, c.RevisionId, q.RobotCode, q.ParticipatingStaffUserId,
                Result = result, q.AllStopsReached, q.SafelyStopped, q.LocalizationPassed,
                q.FailureReason, q.EvidenceNote, q.TraversedStopIds, EvidencePhotoUrls = photos }),
        };
        await repo.LockRequestAsync(c.ActorUserId, q.RequestId, "test", ct);
        var prior = await repo.FindTestRequestAsync(c.ActorUserId, q.RequestId, ct);
        if (prior is not null)
        {
            SaveRouteRevisionHandler.EnsureHash(prior.RequestHash, hash);
            return await RouteRevisionMapper.Load(repo, c.RouteId, c.RevisionId, true, ct, schedule);
        }
        var route = await repo.LockRouteAsync(c.RouteId, ct) ?? throw new NotFoundException("Versioned route", c.RouteId);
        var revision = await repo.FindRevisionAsync(c.RevisionId, ct) ?? throw new NotFoundException("Route revision", c.RevisionId);
        if (revision.RouteId != route.Id || await repo.GetSubmissionsAsync(revision.Id, ct) is not { Count: > 0 })
            throw new ConflictException("Only a submitted route revision can be tested.", "ROUTE_NOT_SUBMITTED");
        await SubmitRouteRevisionHandler.EnsurePoisStillPass(repo, revision.Id, ct);
        await RouteStartPoi.EnsureStillVerifiedAsync(repo, revision, ct);
        var stops = await repo.GetStopsAsync(revision.Id, ct);
        var traversed = revision.ViewerChoosesNextStop ? RequireTraversedOrder(stops, q.TraversedStopIds) : null;
        // Nobody types a duration any more: the run stores the estimate the schedule uses, until the column is dropped.
        var estimated = Tours.TourSchedule.EstimatedDurationSeconds(revision, stops, schedule.EstimatedSpeedMetersPerSecond);
        var staff = await repo.FindUserAsync(q.ParticipatingStaffUserId, ct);
        if (staff is null || !staff.IsActive ||
            !ApplicationRoles.TryResolve(staff.UserRoles.Select(r => r.Role), out var participantRole) ||
            participantRole != ApplicationRoles.Staff)
            throw new ConflictException("The participating operator must be an active Staff account, recorded explicitly.", "STAFF_PARTICIPANT_REQUIRED");
        if (q.ParticipatingStaffUserId == c.ActorUserId) throw new ConflictException("Technical checker and participating Staff must be distinct accounts.", "SEPARATE_TEST_ROLES_REQUIRED");
        var found = await repo.FindPhysicalRobotAsync(q.RobotCode.Trim(), ct) ?? throw new NotFoundException("Physical robot", q.RobotCode.Trim());
        await repo.LockRobotDeploymentStateAsync(found.Id, ct);
        // Read again behind the lock: deactivation or a key reissue may have changed the robot meanwhile.
        var robot = await repo.FindPhysicalRobotAsync(found.RobotCode, ct) ?? throw new NotFoundException("Physical robot", found.RobotCode);
        RobotLifecycleRules.EnsureActive(robot);
        var deployment = await repo.GetLatestDeploymentForRobotAsync(robot.Id, ct);
        var map = await repo.GetMapAsync(revision.MapVersionId, ct) ?? throw new NotFoundException("Map version", revision.MapVersionId);
        // ADR-0066: the shared readiness rule; a key reissue clears the connection confirmation, which it checks too.
        if (RobotMapReadiness.EvaluateForRoute(robot, deployment, map, revision) is { IsReady: false } readiness)
            throw new ConflictException(readiness.Message!, readiness.Code!);
        var now = clock.GetUtcNow();
        var routeRuns = await repo.GetTestRunsForRouteAsync(route.Id, ct);
        var targetNavigation = RouteNavigationConfigurationFactory.FromRevision(revision, stops);
        var latestForConfiguration = routeRuns.Where(run => run.RouteRevision is not null &&
            RouteNavigationConfigurationFactory.SameNavigation(
                RouteNavigationConfigurationFactory.FromRevision(run.RouteRevision, run.RouteRevision.RouteRevisionStops.ToArray()), targetNavigation))
            .OrderBy(run => run.CheckedAt).ThenBy(run => run.Id).LastOrDefault();
        if (latestForConfiguration is not null && latestForConfiguration.CheckedAt >= now)
            now = latestForConfiguration.CheckedAt.AddMilliseconds(1);
        var run = new RouteTestRun { Id = Guid.NewGuid(), RouteRevisionId = revision.Id, NavigationFingerprint = revision.NavigationFingerprint,
            MapVersionId = map.Id, MapDeploymentCheckId = deployment!.Id, MapPackageSha256 = map.PackageSha256, RobotId = robot.Id, CheckedByUserId = c.ActorUserId,
            ParticipatingStaffUserId = q.ParticipatingStaffUserId, ResultCode = result, AllStopsReached = q.AllStopsReached,
            SafelyStopped = q.SafelyStopped, LocalizationPassed = q.LocalizationPassed, MeasuredDurationSeconds = Tours.TourSchedule.StoredDurationSeconds(estimated),
            FailureReason = string.IsNullOrWhiteSpace(q.FailureReason) ? null : q.FailureReason.Trim(), EvidenceNote = q.EvidenceNote.Trim(),
            RequestId = q.RequestId, RequestHash = hash, CheckedAt = now, MeasurementBasis = RouteMeasurementBasis.TotalWithDwell,
            TraversedStopIdsJson = RouteVerification.WriteTraversed(traversed, stops),
            EvidencePhotoUrlsJson = TechnicalEvidencePhotos.Write(photos) };
        repo.Add(run);
        repo.AddAudit(new AuditLog { ActorUserId = c.ActorUserId, RobotId = robot.Id, Action = result == "PASS" ? "ROUTE_TEST_PASSED" : "ROUTE_TEST_FAILED",
            EntityType = "RouteRevision", EntityId = revision.Id.ToString("D"), ResultCode = result, OccurredAt = now,
            DataJson = JsonSerializer.Serialize(new { revision.RevisionNumber, map.Id, robot.RobotCode, q.ParticipatingStaffUserId, EstimatedDurationSeconds = estimated,
                EvidencePhotoCount = photos.Count }) });
        var view = await RouteRevisionMapper.Load(repo, route.Id, revision.Id, true, ct, schedule);
        var testView = new RouteTestRunView(run.Id, run.RouteRevisionId, run.MapVersionId,
            Convert.ToHexString(run.MapPackageSha256).ToLowerInvariant(), robot.RobotCode, run.CheckedByUserId,
            run.ParticipatingStaffUserId, run.ResultCode, run.AllStopsReached, run.SafelyStopped,
            run.LocalizationPassed, run.MeasuredDurationSeconds, run.FailureReason, run.EvidenceNote, run.CheckedAt, run.MeasurementBasis,
            (await repo.FindUserAsync(c.ActorUserId, ct))?.FullName, staff.FullName, traversed,
            RouteVerification.TraversedStops(run.TraversedStopIdsJson, stops), photos);
        // The new run is not committed yet, so the loaded view still describes the previous one.
        var applied = RouteVerification.Evaluate(revision, stops,
            [.. RouteVerification.RunsOnPath(routeRuns, targetNavigation), new RouteVerification.Run(run, stops)]);
        return view with { VerificationStatus = applied.Status, EffectiveTestRunId = applied.Effective?.Id, TestRuns = [.. view.TestRuns, testView],
            ScheduleFit = Tours.TourSchedule.ScheduleFit(schedule, estimated), ExpectedDurationSeconds = estimated,
            LegCoverage = applied.LegCoverage };
    }

    public const string TraversedOrderInvalidCode = "ROUTE_TEST_ORDER_INVALID";

    /// <summary>
    /// ADR-0065: on a voting route the run names the revision's stops in the order driven, starting with the first POI
    /// and naming every POI once; the legs it drove count towards the route's coverage.
    /// </summary>
    internal static IReadOnlyList<Guid> RequireTraversedOrder(IReadOnlyList<RouteRevisionStop> stops, IReadOnlyList<Guid>? stopIds)
    {
        var orderById = stops.ToDictionary(stop => stop.Id, stop => stop.StopOrder);
        var order = stopIds?.Select(id => orderById.TryGetValue(id, out var stopOrder) ? stopOrder : 0).ToArray();
        if (RouteLegCoverage.OrderProblem(stops.Count, order) is { } problem)
            throw new ConflictException(problem, TraversedOrderInvalidCode);
        return stopIds!.ToArray();
    }
}
