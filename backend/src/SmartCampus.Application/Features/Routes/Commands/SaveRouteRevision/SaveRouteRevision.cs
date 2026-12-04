using System.Security.Cryptography;
using System.Text.Json;
using FluentValidation;
using MediatR;
using SmartCampus.Application.Common.Abstractions.Messaging;
using SmartCampus.Application.Common.Abstractions.Persistence;
using SmartCampus.Application.Common.Exceptions;
using SmartCampus.Application.Features.MapPoi;
using SmartCampus.Domain.Entities;

namespace SmartCampus.Application.Features.Routes;

public sealed record SaveRouteRevisionCommand(Guid ActorUserId, Guid? RouteId, RouteRevisionDraftInput Input)
    : IRouteMutationCommand<RouteRevisionView>;
public sealed class RouteRevisionDraftValidator : AbstractValidator<SaveRouteRevisionCommand>
{
    public RouteRevisionDraftValidator(RouteRuleSettings rules)
    {
        RuleFor(c => c.Input.RequestId).NotEmpty();
        RuleFor(c => c.Input.ExpectedCurrentRevision).GreaterThanOrEqualTo(0);
        RuleFor(c => c.Input.Name).NotEmpty().MaximumLength(150);
        RuleFor(c => c.Input.Description).MaximumLength(1000);
        RuleFor(c => c.Input.MapVersionId).NotEmpty();
        RuleFor(c => c.Input.StartX).Must(Route.Coordinate);
        RuleFor(c => c.Input.StartY).Must(Route.Coordinate);
        RuleFor(c => c.Input.StartYaw).Must(Route.Heading);
        RuleFor(c => c.Input.EndMode).Must(value => value is "POSE" or "LAST_POI");
        RuleFor(c => c.Input.EndX).Must(value => !value.HasValue || Route.Coordinate(value.Value));
        RuleFor(c => c.Input.EndY).Must(value => !value.HasValue || Route.Coordinate(value.Value));
        RuleFor(c => c.Input.EndYaw).Must(value => !value.HasValue || Route.Heading(value.Value));
        RuleFor(c => c.Input.Stops).NotNull()
            .Must(stops => stops is not null && stops.Count >= rules.MinStops && stops.Count <= RouteRuleSettings.MaxStops)
            .WithMessage($"Tuyến cần từ {rules.MinStops} đến {RouteRuleSettings.MaxStops} điểm dừng.");
        RuleForEach(c => c.Input.Stops).ChildRules(stop =>
        {
            stop.RuleFor(s => s.PoiRevisionId).NotEmpty();
            stop.RuleFor(s => s.DwellSeconds).InclusiveBetween(RouteRuleSettings.MinDwellSeconds, RouteRuleSettings.MaxDwellSeconds)
                .WithMessage($"Thời gian dừng mỗi điểm phải từ {RouteRuleSettings.MinDwellSeconds} đến {RouteRuleSettings.MaxDwellSeconds} giây.");
            stop.RuleFor(s => s.HeadSteps).NotNull().Must(steps => steps is { Count: > 0 and <= 100 });
            stop.RuleForEach(s => s.HeadSteps).ChildRules(step =>
            {
                step.RuleFor(x => x.Preset).Must(v => v is "FRONT" or "LEFT" or "RIGHT");
                step.RuleFor(x => x.HoldSeconds).GreaterThan(0);
            });
        });
        RuleFor(c => c).Must(c => c.Input.Stops is not null && c.Input.Stops.All(s =>
            s.HeadSteps is not null && s.HeadSteps.Sum(h => (long)h.HoldSeconds) <= s.DwellSeconds))
            .WithMessage("Head-step holds must fit within the configured stop dwell.");
        RuleFor(c => c).Must(c => c.Input.Stops is not null &&
            c.Input.Stops.Select(s => s.PoiRevisionId).Distinct().Count() == c.Input.Stops.Count)
            .WithMessage("A POI revision may appear only once in a fixed route.");
        RuleFor(c => c).Must(c => c.Input.EndMode != "POSE" ||
            c.Input.EndX.HasValue && c.Input.EndY.HasValue && c.Input.EndYaw.HasValue)
            .WithMessage("POSE end mode requires end X, Y and yaw.");
        RuleFor(c => c).Must(c => c.Input.EndMode != "LAST_POI" ||
            !c.Input.EndX.HasValue && !c.Input.EndY.HasValue && !c.Input.EndYaw.HasValue)
            .WithMessage("LAST_POI end mode must not include an end pose.");
    }
}

public sealed class SaveRouteRevisionHandler(IRouteRevisionRepository repo, IMapVersionRepository mapRepository, MapPoiSettings settings, RouteRuleSettings rules,
    Tours.TourScheduleSettings schedule, TimeProvider clock)
    : IRequestHandler<SaveRouteRevisionCommand, RouteRevisionView>
{
    public async Task<RouteRevisionView> Handle(SaveRouteRevisionCommand c, CancellationToken ct)
    {
        var i = c.Input;
        // The flag joins the hash only when set, so a fixed-route request hashes as it did before ADR-0065.
        var hash = i.ViewerChoosesNextStop
            ? Hash(new { c.RouteId, i.ExpectedCurrentRevision, i.Name, i.Description, i.MapVersionId,
                i.StartX, i.StartY, i.StartYaw, i.EndMode, i.EndX, i.EndY, i.EndYaw, i.Stops, i.ViewerChoosesNextStop })
            : Hash(new { c.RouteId, i.ExpectedCurrentRevision, i.Name, i.Description, i.MapVersionId,
                i.StartX, i.StartY, i.StartYaw, i.EndMode, i.EndX, i.EndY, i.EndYaw, i.Stops });
        await repo.LockRequestAsync(c.ActorUserId, i.RequestId, "save", ct);
        var prior = await repo.FindRequestAsync(c.ActorUserId, i.RequestId, ct);
        if (prior is not null)
        {
            EnsureHash(prior.RequestHash, hash);
            return await RouteRevisionMapper.Load(repo, prior.RouteId, prior.Id, true, ct, schedule);
        }
        EnsureRouteShape(i);

        Route? route;
        RouteRevision? current = null;
        if (c.RouteId.HasValue)
        {
            route = await repo.LockRouteAsync(c.RouteId.Value, ct) ?? throw new NotFoundException("Versioned route", c.RouteId.Value);
            current = await repo.GetCurrentRevisionAsync(route.Id, ct);
            if (current?.RevisionNumber != i.ExpectedCurrentRevision)
                throw new ConflictException("Route revision changed; reload history before saving.", "STALE_ROUTE_REVISION");
        }
        else
        {
            if (i.ExpectedCurrentRevision != 0) throw new ConflictException("A new route must start at revision zero.", "STALE_ROUTE_REVISION");
            route = null;
        }

        var map = await repo.GetMapAsync(i.MapVersionId, ct) ?? throw new NotFoundException("Map version", i.MapVersionId);
        // ADR-0062: the POI proposal row locks come before the map lock, the order the POI writers use. Discard and
        // retire take the same row lock, so they either commit first (and this refuses) or wait and see these stops.
        await EnsurePoisUsableAsync(i.Stops.Select(s => s.PoiRevisionId).ToArray(), ct);
        await mapRepository.LockMapPreparationStateAsync(map.Id, ct);
        await MapRetirement.EnsureActiveAsync(mapRepository, map.Id, ct);
        (await MapPreparationEligibility.LoadAsync(mapRepository, map, ct)).EnsureCanUse();
        var poiIds = i.Stops.Select(s => s.PoiRevisionId).ToArray();
        var evidence = await repo.GetPoiEvidenceAsync(poiIds, ct);
        if (evidence.Count != poiIds.Length) throw new ConflictException("Every selected POI revision must have effective technical verification evidence.", "POI_VERIFICATION_REQUIRED");
        var byId = evidence.ToDictionary(e => e.Revision.Id);
        foreach (var id in poiIds)
        {
            var selected = byId[id];
            if (selected.Revision.MapVersionId != map.Id || selected.Verification.MapVersionId != map.Id)
                throw new ConflictException("All POI revisions and their verification evidence must use the selected exact map version.", "MAP_VERSION_MISMATCH");
            if (selected.Verification.ResultCode != "PASS" || !CryptographicOperations.FixedTimeEquals(selected.Revision.NavigationFingerprint, selected.Verification.NavigationFingerprint))
                throw new ConflictException("Every selected POI revision must have an effective PASS for its navigation fingerprint.", "POI_VERIFICATION_REQUIRED");
            var latest = await repo.GetEffectivePoiVerificationAsync(selected.Revision.ProposalId, selected.Revision.NavigationFingerprint, ct);
            if (latest?.Id != selected.Verification.Id || latest.ResultCode != "PASS")
                throw new ConflictException("A newer POI verification result supersedes the selected PASS.", "POI_VERIFICATION_STALE");
        }
        EnsureEachPoiOnce(poiIds.Select(id => byId[id].Revision).ToArray());
        // ADR-0083: the start is a POI Technical verified, other than the stops; it needs no narration. Its proposal is not
        // locked like the stops' (that lock must precede the map lock): a discard or retire racing this save is caught when
        // the revision is submitted or tested, which look the start POI up again.
        var start = await RouteStartPoi.RequireAsync(repo, map.Id, i.StartX, i.StartY, i.StartYaw,
            poiIds.Select(id => byId[id].Revision.ProposalId).ToArray(), ct);
        // ADR-0060: a route uses only narration a second Staff approved. The text is snapshotted below; changing it later
        // does not touch this revision, and it is not part of the navigation fingerprint.
        var narrationByProposal = (await repo.GetApprovedNarrationsAsync(
            poiIds.Select(id => byId[id].Revision.ProposalId).Distinct().ToArray(), ct)).ToDictionary(n => n.ProposalId);
        foreach (var id in poiIds)
            if (!narrationByProposal.ContainsKey(byId[id].Revision.ProposalId))
                throw new ConflictException($"POI {byId[id].Revision.Name} chưa có thuyết minh đã duyệt.", PoiNarrationNotApprovedCode);
        // A request that would only copy the newest save adds a useless row to the history and Technical's queue. A save
        // that only picks up newly approved narration is not a copy (ADR-0060). A repeated RequestId returned above.
        if (current is not null && SameContent(current, await repo.GetStopsAsync(current.Id, ct), i,
                poiIds.ToDictionary(id => id, id => narrationByProposal[byId[id].Revision.ProposalId].Id)))
            throw new ConflictException("Bản lưu này giống hệt bản đang dùng, không có gì để lưu.", UnchangedCode);
        EnsureStopSeparation(i, poiIds.Select(id => byId[id].Revision).ToArray());
        // docs/lich-tour-theo-ca.md §4: dwell alone, before any travel, already longer than the longest shift can hold.
        var totalDwell = i.Stops.Sum(stop => stop.DwellSeconds);
        if (totalDwell > schedule.LongestShiftMaxSeconds)
            throw new ConflictException($"Tổng thời gian dừng {totalDwell / 60} phút {totalDwell % 60} giây vượt thời lượng tối đa của ca dài nhất ({schedule.LongestShiftMaxSeconds / 60} phút). Giảm thời gian dừng hoặc bớt điểm dừng.", Tours.TourSchedule.RouteTooLongForShift);
        var package = MapPackageValidator.Validate(map.PackageBytes);
        var previous = current?.MapVersionId == map.Id ? current : null;
        EnsureWrittenPose(package, i.StartX, i.StartY, i.StartYaw, previous?.StartX, previous?.StartY);
        if (i.EndMode == "POSE")
        {
            var endX = i.EndX ?? throw new ValidationException("Cần nhập X của điểm kết thúc.");
            var endY = i.EndY ?? throw new ValidationException("Cần nhập Y của điểm kết thúc.");
            var endYaw = i.EndYaw ?? throw new ValidationException("Cần nhập hướng của điểm kết thúc.");
            EnsureWrittenPose(package, endX, endY, endYaw, previous?.EndX, previous?.EndY);
        }

        var now = clock.GetUtcNow();
        var routeId = route?.Id ?? Guid.NewGuid();
        var number = i.ExpectedCurrentRevision + 1;
        if (route is null)
        {
            route = new Route { Id = routeId, AuthoringMode = "VERSIONED", Name = i.Name.Trim(), Description = Clean(i.Description),
                MapKey = map.MapKey, MapFrame = map.FrameId, StartX = i.StartX, StartY = i.StartY, StartYaw = i.StartYaw,
                EndMode = i.EndMode, EndX = i.EndX, EndY = i.EndY, EndYaw = i.EndYaw, IsActive = true, CreatedAt = now };
            repo.Add(route);
        }
        var fingerprint = ConfigurationFingerprint(map.Id, map.PackageSha256, i, evidence);
        var targetNavigation = RouteNavigationConfigurationFactory.FromDraft(map.Id, map.PackageSha256, i, byId);
        var retainedRouteRuns = route is null ? Array.Empty<RouteTestRun>() : await repo.GetTestRunsForRouteAsync(route.Id, ct);
        var inheritedRuns = RouteVerification.RunsOnPath(retainedRouteRuns, targetNavigation);
        var inheritedRun = inheritedRuns.Count == 0 ? null : inheritedRuns[^1].Record;
        var revision = new RouteRevision
        {
            Id = Guid.NewGuid(), RouteId = routeId, RevisionNumber = number, Name = i.Name.Trim(), Description = Clean(i.Description),
            MapVersionId = map.Id, MapPackageSha256 = map.PackageSha256, StartX = i.StartX, StartY = i.StartY, StartYaw = i.StartYaw,
            EndMode = i.EndMode, EndX = i.EndX, EndY = i.EndY, EndYaw = i.EndYaw, ViewerChoosesNextStop = i.ViewerChoosesNextStop,
            NavigationFingerprint = fingerprint, RequestId = i.RequestId, RequestHash = hash,
            CreatedByUserId = c.ActorUserId, CreatedAt = now
        };
        revision.Route = route!;
        repo.Add(revision);
        var stopIds = new Guid[i.Stops.Count];
        var stopRows = new RouteRevisionStop[i.Stops.Count];
        for (var index = 0; index < i.Stops.Count; index++)
        {
            var selected = byId[i.Stops[index].PoiRevisionId];
            stopIds[index] = Guid.NewGuid();
            repo.Add(stopRows[index] = new RouteRevisionStop { Id = stopIds[index], RouteRevisionId = revision.Id, RouteRevision = revision,
                PoiProposalRevisionId = selected.Revision.Id, SourcePoiVerificationRecordId = selected.Verification.Id,
                MapVersionId = map.Id, PoiNavigationFingerprint = selected.Revision.NavigationFingerprint,
                StopOrder = index + 1, DwellSeconds = i.Stops[index].DwellSeconds,
                HeadStepsJson = Route.WriteHeadSteps(i.Stops[index].HeadSteps), Name = selected.Revision.Name,
                NarrationRevisionId = narrationByProposal[selected.Revision.ProposalId].Id,
                NarrationText = narrationByProposal[selected.Revision.ProposalId].NarrationText,
                // Not copied from the narration any more: no screen plays a stop video; the Tour has its own.
                FallbackVideoUrl = null,
                X = selected.Revision.X, Y = selected.Revision.Y, Yaw = selected.Revision.Yaw, CameraPreset = selected.Revision.CameraPreset });
        }
        repo.AddAudit(new AuditLog { ActorUserId = c.ActorUserId, Action = "ROUTE_REVISION_CREATED", EntityType = "RouteRevision",
            EntityId = revision.Id.ToString("D"), ResultCode = "DRAFT", DataJson = JsonSerializer.Serialize(new { routeId, number, map.Id, map.PackageSha256 }), OccurredAt = now });
        IReadOnlyList<RouteTestRunView> inheritedTestRuns = inheritedRun is null ? [] :
        [new RouteTestRunView(inheritedRun.Id, inheritedRun.RouteRevisionId, inheritedRun.MapVersionId,
            Convert.ToHexString(inheritedRun.MapPackageSha256).ToLowerInvariant(),
            await repo.GetRobotCodeAsync(inheritedRun.RobotId, ct) ?? "", inheritedRun.CheckedByUserId,
            inheritedRun.ParticipatingStaffUserId, inheritedRun.ResultCode, inheritedRun.AllStopsReached,
            inheritedRun.SafelyStopped, inheritedRun.LocalizationPassed, inheritedRun.MeasuredDurationSeconds,
            inheritedRun.FailureReason, inheritedRun.EvidenceNote, inheritedRun.CheckedAt, inheritedRun.MeasurementBasis,
            TraversedStopIds: RouteVerification.ReadTraversed(inheritedRun.TraversedStopIdsJson, inheritedRuns[^1].RevisionStops),
            TraversedStops: RouteVerification.TraversedStops(inheritedRun.TraversedStopIdsJson, inheritedRuns[^1].RevisionStops),
            EvidencePhotoUrls: TechnicalEvidence.TechnicalEvidencePhotos.Read(inheritedRun.EvidencePhotoUrlsJson))];
        // docs/lich-tour-theo-ca.md §4: estimated from dwell and the stop positions, the same sum a reservation uses.
        var expected = Tours.TourSchedule.EstimatedDurationSeconds(revision, stopRows, schedule.EstimatedSpeedMetersPerSecond);
        var applied = RouteVerification.Evaluate(revision, stopRows, inheritedRuns);
        return new RouteRevisionView(routeId, revision.Id, number, revision.Name, revision.Description, map.Id, map.MapKey,
            Convert.ToHexString(map.PackageSha256).ToLowerInvariant(), revision.StartX, revision.StartY, revision.StartYaw,
            revision.EndMode, revision.EndX, revision.EndY, revision.EndYaw,
            Convert.ToHexString(fingerprint).ToLowerInvariant(), false, applied.Status, applied.Effective?.Id,
            "INCOMPLETE_CONTENT_AUDIO_DATA", i.Stops.Sum(s => s.DwellSeconds),
            i.Stops.Select((s, index) =>
            {
                var selected = byId[s.PoiRevisionId];
                return new RouteRevisionStopView(stopIds[index], selected.Revision.Id, selected.Verification.Id, index + 1, s.DwellSeconds,
                    s.HeadSteps, selected.Revision.Name, selected.Revision.X, selected.Revision.Y, selected.Revision.Yaw,
                    selected.Revision.CameraPreset, narrationByProposal[selected.Revision.ProposalId].NarrationText,
                    null, selected.Revision.ProposalId);
            }).ToArray(), inheritedTestRuns, [new RouteRevisionSummaryView(revision.Id, number, map.Id,
                Convert.ToHexString(map.PackageSha256).ToLowerInvariant(), Convert.ToHexString(fingerprint).ToLowerInvariant(), false,
                applied.Status, applied.Effective?.Id, revision.CreatedAt, revision.ViewerChoosesNextStop, applied.LegCoverage)], [],
            ScheduleFit: Tours.TourSchedule.ScheduleFit(schedule, expected), ExpectedDurationSeconds: expected,
            ViewerChoosesNextStop: revision.ViewerChoosesNextStop, LegCoverage: applied.LegCoverage,
            StartPoiRevisionId: start.Revision.Id, StartPoiName: start.Revision.Name);
    }

    private async Task EnsurePoisUsableAsync(IReadOnlyCollection<Guid> poiRevisionIds, CancellationToken ct)
    {
        var revisions = await repo.FindPoiRevisionsAsync(poiRevisionIds, ct);
        var proposals = await repo.LockPoiProposalsAsync(revisions.Select(r => r.ProposalId).Distinct().ToArray(), ct);
        foreach (var revision in revisions)
        {
            if (!proposals.TryGetValue(revision.ProposalId, out var proposal)) continue;
            if (proposal.DiscardedAt is not null)
                throw new ConflictException($"POI {revision.Name} đã bị xoá khỏi danh sách. Bỏ điểm dừng này khỏi tuyến.",
                    PoiProposalRules.DiscardedCode);
            if (proposal.RetiredAt is not null)
                throw new ConflictException($"POI {revision.Name} đã ngưng dùng. Bỏ khỏi tuyến hoặc dùng lại POI.",
                    PoiProposalRules.RetiredCode);
        }
    }

    // ADR-0061: a stop points at one exact POI revision, so the revision-id check in the validator lets two revisions of
    // one POI into the same route. A POI is visited once; the stop keeps the revision the route was tested with.
    private static void EnsureEachPoiOnce(IReadOnlyList<PoiProposalRevision> stops)
    {
        var duplicate = stops.GroupBy(stop => stop.ProposalId).FirstOrDefault(group => group.Count() > 1);
        if (duplicate is not null)
            throw new ConflictException($"POI {duplicate.Last().Name} đã có trong tuyến. Mỗi POI chỉ được dùng một lần.", DuplicatePoiCode);
    }

    public const string DuplicatePoiCode = "ROUTE_DUPLICATE_POI";

    // docs/lich-tour-theo-ca.md §2: the start and each consecutive pair of stops must be MinStopSeparationMeters apart.
    // On a voting route any POI may follow any other, so every pair is compared (ADR-0065). The end is the last POI or
    // the start itself (EnsureRouteShape), so it needs no check of its own.
    private void EnsureStopSeparation(RouteRevisionDraftInput i, IReadOnlyList<PoiProposalRevision> stops)
    {
        var min = rules.MinStopSeparationMeters;
        foreach (var stop in stops)
            if (rules.TooClose(i.StartX, i.StartY, stop.X, stop.Y))
                throw TooClose($"Điểm bắt đầu cách điểm dừng {stop.Name} {Meters(i.StartX, i.StartY, stop.X, stop.Y)} m, cần ít nhất {min} m. Chọn điểm bắt đầu khác.");
        for (var index = 1; index < stops.Count; index++)
            for (var other = i.ViewerChoosesNextStop ? 0 : index - 1; other < index; other++)
            {
                var previous = stops[other];
                var stop = stops[index];
                if (rules.TooClose(previous.X, previous.Y, stop.X, stop.Y))
                    throw TooClose($"Điểm dừng {previous.Name} và {stop.Name} cách nhau {Meters(previous.X, previous.Y, stop.X, stop.Y)} m, cần ít nhất {min} m.");
            }

        static ConflictException TooClose(string message) => new(message, "ROUTE_STOP_TOO_CLOSE");
        static string Meters(decimal ax, decimal ay, decimal bx, decimal by) =>
            RouteRuleSettings.Distance(ax, ay, bx, by).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
    }

    // A pose kept from the current revision on the same map may predate the clearance rule; see PoiProposalRules.
    private void EnsureWrittenPose(ValidatedMapPackage package, decimal x, decimal y, decimal yaw, decimal? previousX, decimal? previousY)
    {
        if (x == previousX && y == previousY) MapPackageValidator.EnsureFreePosition(package, x, y, yaw);
        else MapPackageValidator.EnsureClearPosition(package, x, y, yaw, settings.PoiClearanceMeters);
    }

    public const string UnchangedCode = "ROUTE_REVISION_UNCHANGED";
    public const string EndPoseNotStartCode = "ROUTE_END_POSE_NOT_START";
    public const string VoteStopCountCode = "ROUTE_VOTE_STOP_COUNT";
    public const string VoteDwellTooShortCode = "ROUTE_VOTE_DWELL_TOO_SHORT";
    public const string VoteEndMustReturnCode = "ROUTE_VOTE_END_MUST_RETURN";

    /// <summary>
    /// Rules on the shape of every new save (ADR-0065). The end is the last POI, or a POSE equal to the start pose
    /// ("Quay về điểm bắt đầu"); revisions saved earlier with a separate end pose keep it and still run. A voting route
    /// also needs at least 3 POIs within the overall route limit, a dwell of at least <see cref="RouteRuleSettings.MinVoteDwellSeconds"/> s at each, and the
    /// return to the start.
    /// </summary>
    public static void EnsureRouteShape(RouteRevisionDraftInput i)
    {
        var returnsToStart = i.EndMode == "POSE" && i.EndX == i.StartX && i.EndY == i.StartY && i.EndYaw == i.StartYaw;
        if (i.ViewerChoosesNextStop)
        {
            if (i.Stops.Count is < RouteRuleSettings.MinVoteStops or > RouteRuleSettings.MaxVoteStops)
                throw new ConflictException($"Tuyến cho Viewer chọn điểm tiếp theo cần từ {RouteRuleSettings.MinVoteStops} đến {RouteRuleSettings.MaxVoteStops} điểm dừng (đang có {i.Stops.Count}).",
                    VoteStopCountCode);
            if (i.Stops.Any(stop => stop.DwellSeconds < RouteRuleSettings.MinVoteDwellSeconds))
                throw new ConflictException($"Tuyến cho Viewer chọn điểm tiếp theo cần dừng ít nhất {RouteRuleSettings.MinVoteDwellSeconds} giây ở mỗi điểm để Viewer kịp bình chọn.",
                    VoteDwellTooShortCode);
            if (!returnsToStart)
                throw new ConflictException("Tuyến cho Viewer chọn điểm tiếp theo phải kết thúc bằng \"Quay về điểm bắt đầu\".", VoteEndMustReturnCode);
        }
        if (i.EndMode == "POSE" && !returnsToStart)
            throw new ConflictException("Điểm kết thúc chỉ được là \"Dừng tại điểm dừng cuối\" hoặc \"Quay về điểm bắt đầu\". Chọn lại điểm kết thúc.",
                EndPoseNotStartCode);
    }

    /// <summary>
    /// Whether <paramref name="input"/> would save exactly <paramref name="current"/>: name, description, map, each stop's
    /// POI revision in order with its dwell and camera steps, start and end. Name and description compare as saved (trimmed).
    /// <paramref name="approvedNarration"/> maps each sent POI revision to the narration a save would snapshot now: a stop
    /// saved with older narration differs, since saving again is how a route takes newly approved wording (ADR-0060).
    /// </summary>
    public static bool SameContent(RouteRevision current, IReadOnlyList<RouteRevisionStop> stops, RouteRevisionDraftInput input,
        IReadOnlyDictionary<Guid, Guid> approvedNarration)
    {
        if (current.Name != input.Name.Trim() || current.Description != Clean(input.Description)) return false;
        if (current.MapVersionId != input.MapVersionId || current.StartX != input.StartX || current.StartY != input.StartY
            || current.StartYaw != input.StartYaw || current.EndMode != input.EndMode || current.EndX != input.EndX
            || current.EndY != input.EndY || current.EndYaw != input.EndYaw
            || current.ViewerChoosesNextStop != input.ViewerChoosesNextStop) return false;
        var ordered = stops.OrderBy(stop => stop.StopOrder).ToArray();
        if (ordered.Length != input.Stops.Count) return false;
        for (var index = 0; index < ordered.Length; index++)
        {
            var (saved, sent) = (ordered[index], input.Stops[index]);
            if (saved.PoiProposalRevisionId != sent.PoiRevisionId || saved.DwellSeconds != sent.DwellSeconds
                || !Route.ReadHeadSteps(saved.HeadStepsJson).SequenceEqual(sent.HeadSteps)
                || saved.NarrationRevisionId != approvedNarration.GetValueOrDefault(sent.PoiRevisionId)) return false;
        }
        return true;
    }
    public const string PoiNarrationNotApprovedCode = "POI_NARRATION_NOT_APPROVED";

    internal static string Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null! : value.Trim();
    internal static byte[] Hash<T>(T value) => SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value));
    internal static void EnsureHash(byte[] prior, byte[] current)
    {
        if (!CryptographicOperations.FixedTimeEquals(prior, current)) throw new ConflictException("RequestId was already used with different route revision content.", "IDEMPOTENCY_CONFLICT");
    }
    /// <summary>The path fingerprint. The vote flag joins it only when set, so a fixed route keeps its earlier fingerprint.</summary>
    internal static byte[] ConfigurationFingerprint(Guid mapId, byte[] checksum, RouteRevisionDraftInput input, IReadOnlyList<RoutePoiRevisionEvidence> evidence)
    {
        var checksumHex = Convert.ToHexString(checksum);
        var stops = input.Stops.Select((s, index) =>
        {
            var poi = evidence.Single(e => e.Revision.Id == s.PoiRevisionId).Revision;
            return new { NavigationFingerprint = Convert.ToHexString(poi.NavigationFingerprint),
                Order = index + 1, poi.CameraPreset, HeadSteps = s.HeadSteps };
        });
        return input.ViewerChoosesNextStop
            ? Hash(new { mapId, Checksum = checksumHex, input.StartX, input.StartY, input.StartYaw, input.EndMode, input.EndX, input.EndY, input.EndYaw,
                Stops = stops, input.ViewerChoosesNextStop })
            : Hash(new { mapId, Checksum = checksumHex, input.StartX, input.StartY, input.StartYaw, input.EndMode, input.EndX, input.EndY, input.EndYaw,
                Stops = stops });
    }
}
