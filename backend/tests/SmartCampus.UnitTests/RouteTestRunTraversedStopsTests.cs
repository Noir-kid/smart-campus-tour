using System.Reflection;
using System.Text.Json;
using SmartCampus.Application.Features.FallbackVideo;
using SmartCampus.Application.Features.Routes;
using SmartCampus.Application.Features.Tours;
using SmartCampus.Domain.Entities;

namespace SmartCampus.UnitTests;

/// <summary>
/// A voting-route run names its driven steps from the revision it was recorded on, so a run carried onto a later save
/// (whose stop ids are new) still reads by POI name on the route-test page.
/// </summary>
public sealed class RouteTestRunTraversedStopsTests
{
    [Theory]
    [InlineData(5)]
    [InlineData(26)]
    [InlineData(100)]
    public async Task Recording_and_reloading_a_large_route_keeps_every_driven_stop_within_the_existing_SQL_column(int count)
    {
        var map = new MapVersion { Id = Guid.NewGuid(), MapKey = "campus", PackageSha256 = [1, 2] };
        var route = new Route { Id = Guid.NewGuid(), Name = "Tham quan", AuthoringMode = "VERSIONED", IsActive = true };
        var revision = Revision(route, map, 1);
        revision.EndMode = "POSE";
        revision.EndX = revision.EndY = revision.EndYaw = 0;
        var stops = Enumerable.Range(1, count).Select(order => Stop(revision, order, $"POI {order}")).ToArray();
        var repository = DispatchProxy.Create<IRouteRevisionRepository, Repository>();
        var stub = (Repository)(object)repository;
        stub.Route = route; stub.Map = map; stub.Revisions = [revision]; stub.Stops = new() { [revision.Id] = stops };
        stub.Staff = new User { Id = Guid.NewGuid(), IsActive = true, FullName = "Staff", UserRoles = [new() { Role = "STAFF" }] };
        stub.Robot = new Robot { Id = Guid.NewGuid(), RobotCode = "AMR", SourceType = "PHYSICAL", AssignedMapVersionId = map.Id,
            FirstAcceptedSyncAt = DateTimeOffset.UtcNow };
        stub.Deployment = new MapDeploymentCheck { Id = Guid.NewGuid(), MapVersionId = map.Id, PackageSha256 = map.PackageSha256,
            LocalizationPassed = true, DisplayPassed = true };
        var schedule = new TourScheduleSettings(TourShiftsFixture.Options, null);
        var driven = new[] { stops[0].Id }.Concat(stops.Skip(1).Reverse().Select(stop => stop.Id)).ToArray();
        var result = await new RecordRouteTestRunHandler(repository, schedule, new CloudinarySettings(), TimeProvider.System).Handle(
            new(Guid.NewGuid(), route.Id, revision.Id, new(Guid.NewGuid(), "AMR", stub.Staff.Id, "PASS", true, true, true, null, "Đã chạy", driven)), default);
        var stored = Assert.IsType<RouteTestRun>(stub.Recorded);
        Assert.InRange(stored.TraversedStopIdsJson!.Length, 1, 1000);
        using var json = JsonDocument.Parse(stored.TraversedStopIdsJson);
        Assert.Equal(count <= 25 ? JsonValueKind.Array : JsonValueKind.Object, json.RootElement.ValueKind);
        Assert.Equal(driven, Assert.Single(result.TestRuns).TraversedStopIds);
        stored.RouteRevision = revision;
        stub.Runs = [stored];
        var reloaded = await new GetRouteRevisionHandler(repository, schedule).Handle(new(route.Id, revision.Id, true), default);
        Assert.Equal(driven, Assert.Single(reloaded.TestRuns).TraversedStopIds);
        Assert.Equal(count + 1, reloaded.LegCoverage!.CoveredCount);
        Assert.Equal("LEGS_INCOMPLETE", reloaded.VerificationStatus);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_run_carried_from_an_earlier_save_names_its_steps_from_that_save(bool compactOrder)
    {
        var map = new MapVersion { Id = Guid.NewGuid(), MapKey = "tang-6-v1", PackageSha256 = [1, 2] };
        var route = new Route { Id = Guid.NewGuid(), Name = "Tham quan", AuthoringMode = "VERSIONED", IsActive = true };
        var first = Revision(route, map, 1);
        var second = Revision(route, map, 2);
        string[] names = ["Thư viện", "Phòng lab", "Hội trường"];
        var firstStops = names.Select((name, index) => Stop(first, index + 1, name)).ToArray();
        var secondStops = names.Select((name, index) => Stop(second, index + 1, name)).ToArray();
        var (a, b, c) = (firstStops[0].Id, firstStops[1].Id, firstStops[2].Id);
        var run = new RouteTestRun
        {
            Id = Guid.NewGuid(), RouteRevisionId = first.Id, RouteRevision = first, MapVersionId = map.Id, MapPackageSha256 = map.PackageSha256,
            ResultCode = "PASS", AllStopsReached = true, SafelyStopped = true, LocalizationPassed = true, EvidenceNote = "ok",
            CheckedAt = new DateTimeOffset(2026, 11, 26, 3, 0, 0, TimeSpan.Zero), TraversedStopIdsJson = $"[\"{a}\",\"{c}\",\"{b}\"]"
        };
        if (compactOrder) run.TraversedStopIdsJson = "{\"stopOrders\":[1,3,2]}";
        var unknown = Guid.NewGuid();
        var odd = new RouteTestRun
        {
            Id = Guid.NewGuid(), RouteRevisionId = first.Id, RouteRevision = first, MapVersionId = map.Id, MapPackageSha256 = map.PackageSha256,
            ResultCode = "FAIL", EvidenceNote = "x", CheckedAt = run.CheckedAt.AddMinutes(1), TraversedStopIdsJson = $"[\"{a}\",\"{unknown}\"]"
        };
        var repository = DispatchProxy.Create<IRouteRevisionRepository, Repository>();
        var stub = (Repository)(object)repository;
        stub.Route = route;
        stub.Map = map;
        stub.Revisions = [first, second];
        stub.Stops = new() { [first.Id] = firstStops, [second.Id] = secondStops };
        stub.Runs = [run, odd];

        var view = await new GetRouteRevisionHandler(repository, new TourScheduleSettings(TourShiftsFixture.Options, null))
            .Handle(new GetRouteRevisionQuery(route.Id, second.Id, false), default);

        var carried = Assert.Single(view.TestRuns, item => item.Id == run.Id);
        Assert.Equal([a, c, b], carried.TraversedStopIds!);
        Assert.DoesNotContain(view.Stops, stop => carried.TraversedStopIds!.Contains(stop.Id));
        Assert.Equal([(a, (int?)1, "Thư viện"), (c, 3, "Hội trường"), (b, 2, "Phòng lab")],
            carried.TraversedStops!.Select(step => (step.StopId, step.StopOrder, step.Name)).ToArray());
        Assert.Equal(firstStops[0].PoiProposalRevisionId, carried.TraversedStops![0].PoiRevisionId);
        // An id the run's revision does not have keeps its place with no name.
        Assert.Equal([(a, (string?)"Thư viện"), (unknown, null)],
            Assert.Single(view.TestRuns, item => item.Id == odd.Id).TraversedStops!.Select(step => (step.StopId, step.Name)).ToArray());
    }

    private static RouteRevision Revision(Route route, MapVersion map, int number) => new()
    {
        Id = Guid.NewGuid(), RouteId = route.Id, RevisionNumber = number, Name = route.Name, MapVersionId = map.Id,
        MapPackageSha256 = map.PackageSha256, NavigationFingerprint = [9], EndMode = "RETURN_TO_START", ViewerChoosesNextStop = true,
        CreatedAt = new DateTimeOffset(2026, 11, 20 + number, 0, 0, 0, TimeSpan.Zero)
    };

    private static RouteRevisionStop Stop(RouteRevision revision, int order, string name)
    {
        var stop = new RouteRevisionStop
        {
            Id = Guid.NewGuid(), RouteRevisionId = revision.Id, RouteRevision = revision, PoiProposalRevisionId = Guid.NewGuid(),
            MapVersionId = revision.MapVersionId, SourcePoiVerificationRecordId = Guid.NewGuid(),
            StopOrder = order, DwellSeconds = 30, HeadStepsJson = "[]", Name = name, CameraPreset = "FRONT",
            PoiNavigationFingerprint = [(byte)order], X = order, Y = order, Yaw = 0
        };
        revision.RouteRevisionStops.Add(stop);
        return stop;
    }

    /// <summary>The route, its revisions, stops and runs; every other read is empty.</summary>
    public class Repository : DispatchProxy
    {
        internal Route Route { get; set; } = null!;
        internal MapVersion Map { get; set; } = null!;
        internal IReadOnlyList<RouteRevision> Revisions { get; set; } = [];
        internal Dictionary<Guid, RouteRevisionStop[]> Stops { get; set; } = [];
        internal IReadOnlyList<RouteTestRun> Runs { get; set; } = [];
        internal User? Staff { get; set; }
        internal Robot? Robot { get; set; }
        internal MapDeploymentCheck? Deployment { get; set; }
        internal RouteTestRun? Recorded { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(IRouteRevisionRepository.Add))
            {
                if (args![0] is RouteTestRun run) Recorded = run;
                return null;
            }
            var stops = Stops.Values.SelectMany(items => items).ToArray();
            return targetMethod.Name switch
            {
                nameof(IRouteRevisionRepository.LockRouteAsync) => Task.FromResult<Route?>(Route),
                nameof(IRouteRevisionRepository.FindRouteAsync) => Task.FromResult<Route?>(Route),
                nameof(IRouteRevisionRepository.FindUserAsync) => Task.FromResult(Staff),
                nameof(IRouteRevisionRepository.FindPhysicalRobotAsync) => Task.FromResult(Robot),
                nameof(IRouteRevisionRepository.GetLatestDeploymentForRobotAsync) => Task.FromResult(Deployment),
                nameof(IRouteRevisionRepository.GetSubmissionsAsync) => Task.FromResult<IReadOnlyList<RouteRevisionSubmission>>([new()]),
                nameof(IRouteRevisionRepository.FindPoiRevisionAsync) => Task.FromResult<PoiProposalRevision?>(
                    stops.FirstOrDefault(stop => stop.PoiProposalRevisionId == (Guid)args![0]!) is { } poiStop
                        ? new() { Id = poiStop.PoiProposalRevisionId, NavigationFingerprint = poiStop.PoiNavigationFingerprint } : null),
                nameof(IRouteRevisionRepository.FindPoiVerificationAsync) => Task.FromResult<PoiVerificationRecord?>(
                    stops.FirstOrDefault(stop => stop.SourcePoiVerificationRecordId == (Guid)args![0]!) is { } verifiedStop
                        ? new() { ResultCode = "PASS", MapVersionId = verifiedStop.MapVersionId, NavigationFingerprint = verifiedStop.PoiNavigationFingerprint } : null),
                nameof(IRouteRevisionRepository.GetEffectivePoiVerificationAsync) => Task.FromResult<PoiVerificationRecord?>(new() { ResultCode = "PASS" }),
                nameof(IRouteRevisionRepository.FindRevisionAsync) => Task.FromResult(Revisions.SingleOrDefault(item => item.Id == (Guid)args![0]!)),
                nameof(IRouteRevisionRepository.GetMapAsync) => Task.FromResult<MapVersion?>(Map),
                nameof(IRouteRevisionRepository.GetStopsAsync) => Task.FromResult<IReadOnlyList<RouteRevisionStop>>(Stops[(Guid)args![0]!]),
                nameof(IRouteRevisionRepository.GetRevisionsAsync) => Task.FromResult(Revisions),
                nameof(IRouteRevisionRepository.GetTestRunsForRouteAsync) => Task.FromResult(Runs),
                // ADR-0083: the start pose is a verified POI on the map.
                nameof(IRouteRevisionRepository.FindPoiEvidenceAtPoseAsync) => Task.FromResult<IReadOnlyList<RoutePoiRevisionEvidence>>(
                    [StartPoi((Guid)args![0]!, (decimal)args[1]!, (decimal)args[2]!, (decimal)args[3]!)]),
                _ => Empty(targetMethod.ReturnType)
            };
        }

        private static RoutePoiRevisionEvidence StartPoi(Guid mapId, decimal x, decimal y, decimal yaw) =>
            new(new PoiProposalRevision { Id = Guid.NewGuid(), ProposalId = Guid.NewGuid(), MapVersionId = mapId, Name = "Bãi đỗ",
                    X = x, Y = y, Yaw = yaw, NavigationFingerprint = [7] },
                new PoiVerificationRecord { Id = Guid.NewGuid(), MapVersionId = mapId, ResultCode = "PASS", NavigationFingerprint = [7] });

        private static object? Empty(Type returnType)
        {
            if (!returnType.IsGenericType) return Task.CompletedTask;
            var result = returnType.GetGenericArguments()[0];
            object? value = result.IsGenericType && result.GetGenericTypeDefinition() is var definition &&
                (definition == typeof(IReadOnlyList<>) || definition == typeof(IReadOnlyCollection<>) || definition == typeof(IEnumerable<>))
                ? Array.CreateInstance(result.GetGenericArguments()[0], 0)
                : result.IsValueType ? Activator.CreateInstance(result) : null;
            return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(result).Invoke(null, [value]);
        }
    }
}
