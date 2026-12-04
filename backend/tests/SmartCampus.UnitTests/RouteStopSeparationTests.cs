using System.Reflection;
using SmartCampus.Application.Common.Abstractions.Persistence;
using SmartCampus.Application.Common.Exceptions;
using SmartCampus.Application.Features.MapPoi;
using SmartCampus.Application.Features.Routes;
using SmartCampus.Domain.Entities;

namespace SmartCampus.UnitTests;

/// <summary>docs/lich-tour-theo-ca.md §2: distances between the start and the stops; ADR-0065: no separate end pose.</summary>
public sealed class RouteStopSeparationTests
{
    // Every POI made by Poi() is served back by the stub repository; declared first so it exists for the fields below.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, RoutePoiRevisionEvidence> Registry = new();
    private static readonly MapVersion Map = new() { Id = Guid.NewGuid(), PackageSha256 = new byte[32] };
    private static readonly RoutePoiRevisionEvidence Library = Poi("Thư viện", 2m, 2m);
    private static readonly RoutePoiRevisionEvidence Lab = Poi("Phòng lab", 4m, 2m);

    [Theory]
    [InlineData(2.5, 2.0)]   // 0.5 m from Thư viện
    [InlineData(2.0, 2.0)]   // on Thư viện itself, as when its pose was picked for the start
    public async Task A_start_closer_than_the_minimum_to_a_stop_is_refused_with_the_stop_name(double x, double y)
    {
        var error = await Save(Draft((decimal)x, (decimal)y, Library, Lab));
        Assert.Equal("ROUTE_STOP_TOO_CLOSE", error?.Code);
        Assert.Contains("Thư viện", error!.Message);
    }

    [Fact]
    public async Task A_start_exactly_the_minimum_away_passes_the_separation_rule() =>
        Assert.Null(await Save(Draft(2m, 1m, Library, Lab)));

    [Fact]
    public async Task The_start_must_be_clear_of_every_stop_not_only_the_first() =>
        Assert.Contains("Phòng lab", (await Save(Draft(4m, 2.5m, Library, Lab)))!.Message);

    [Fact]
    public async Task Consecutive_stops_closer_than_the_minimum_are_refused()
    {
        var error = await Save(Draft(0m, 0m, Library, Poi("Sảnh", 2.6m, 2m)));
        Assert.Equal("ROUTE_STOP_TOO_CLOSE", error?.Code);
        Assert.Contains("Thư viện", error!.Message);
        Assert.Contains("Sảnh", error.Message);
    }

    // ADR-0065: a new save may no longer end at a separate pose, near the last stop or far from it.
    [Theory]
    [InlineData(4.5)]
    [InlineData(5.0)]
    public async Task A_separate_end_pose_is_refused_on_a_new_save(double endX)
    {
        var error = await Record.ExceptionAsync(() => Handler().Handle(new SaveRouteRevisionCommand(Guid.NewGuid(), null,
            Draft(0m, 0m, Library, Lab) with { EndMode = "POSE", EndX = (decimal)endX, EndY = 2m, EndYaw = 0m }), default));
        Assert.Equal("ROUTE_END_POSE_NOT_START", Assert.IsType<ConflictException>(error).Code);
    }

    // ADR-0065: on a voting route any POI may follow any other, so POIs that are not neighbours in StopOrder count too.
    [Fact]
    public async Task A_voting_route_compares_every_pair_of_POIs()
    {
        var nearLibrary = Poi("Sảnh thư viện", 2.5m, 2m);
        var draft = Draft(0m, 0m, Library, Lab, nearLibrary);
        Assert.Null(await Save(draft));
        var error = await Save(draft with { EndMode = "POSE", EndX = 0m, EndY = 0m, EndYaw = 0m, ViewerChoosesNextStop = true });
        Assert.Equal("ROUTE_STOP_TOO_CLOSE", error?.Code);
        Assert.Contains("Thư viện", error!.Message);
        Assert.Contains("Sảnh thư viện", error.Message);
    }

    private static SaveRouteRevisionHandler Handler() => new(RouteRepository(), MapRepository(), new MapPoiSettings(null),
        new RouteRuleSettings(null, null), TourShiftsFixture.Settings, TimeProvider.System);

    [Fact]
    public async Task Return_to_start_is_always_allowed() =>
        Assert.Null(await Save(Draft(0m, 0m, Library, Lab) with { EndMode = "POSE", EndX = 0m, EndY = 0m, EndYaw = 0m }));

    [Fact]
    public async Task The_minimum_comes_from_configuration() =>
        Assert.Null(await Save(Draft(2.5m, 2m, Library, Lab), new RouteRuleSettings(null, 0.4m)));

    [Theory]
    [InlineData(18, 5400, false)] // 18 x 300 s fills the 90 minutes a two-hour shift holds.
    [InlineData(19, 5700, true)]
    public async Task Total_dwell_over_the_longest_shift_is_refused(int stopCount, int totalDwell, bool refused)
    {
        // docs/lich-tour-theo-ca.md §4: dwell alone already longer than any shift can hold.
        var stops = Enumerable.Range(0, stopCount).Select(index => Poi($"Điểm {index + 1}", 10m + index * 1.5m, 2m)).ToArray();
        var draft = Draft(0m, 0m, stops) with { Stops = stops.Select(s => new RouteRevisionStopInput(s.Revision.Id, 300, [new("FRONT", 30)])).ToArray() };
        Assert.Equal(totalDwell, draft.Stops.Sum(stop => stop.DwellSeconds));
        var handler = new SaveRouteRevisionHandler(RouteRepository(), MapRepository(), new MapPoiSettings(null),
            new RouteRuleSettings(null, null), TourShiftsFixture.Settings, TimeProvider.System);
        var error = await Record.ExceptionAsync(() => handler.Handle(new SaveRouteRevisionCommand(Guid.NewGuid(), null, draft), default));
        Assert.Equal(refused, error is ConflictException { Code: "ROUTE_TOO_LONG_FOR_SHIFT" });
        Assert.IsNotType<NotImplementedException>(error);
    }

    private static RouteRevisionDraftInput Draft(decimal startX, decimal startY, params RoutePoiRevisionEvidence[] stops) =>
        new(Guid.NewGuid(), 0, "Tuyến thử", null, Map.Id, startX, startY, 0m, "LAST_POI", null, null, null,
            stops.Select(s => new RouteRevisionStopInput(s.Revision.Id, 30, [new("FRONT", 30)])).ToArray());

    /// <summary>The ROUTE_STOP_TOO_CLOSE conflict, or null when the handler got past the rule.</summary>
    private static async Task<ConflictException?> Save(RouteRevisionDraftInput draft, RouteRuleSettings? rules = null)
    {
        var handler = new SaveRouteRevisionHandler(RouteRepository(), MapRepository(), new MapPoiSettings(null),
            rules ?? new RouteRuleSettings(null, null), TourShiftsFixture.Settings, TimeProvider.System);
        try
        {
            await handler.Handle(new SaveRouteRevisionCommand(Guid.NewGuid(), null, draft), default);
        }
        catch (ConflictException error) when (error.Code == "ROUTE_STOP_TOO_CLOSE")
        {
            return error;
        }
        catch (Exception error) when (error is not NotImplementedException and not ConflictException)
        {
            // The stub map has no package, so the step after the rule fails; that proves the rule let it through.
        }
        return null;
    }

    // ADR-0061: a route visits a POI once, whichever revisions of it the stops name.
    [Fact]
    public async Task Two_revisions_of_one_POI_in_a_route_are_refused_before_the_distance_rule()
    {
        var renamed = Poi("Thư viện mới", 2m, 2.1m, proposalId: Library.Revision.ProposalId);
        var handler = new SaveRouteRevisionHandler(RouteRepository(), MapRepository(), new MapPoiSettings(null),
            new RouteRuleSettings(null, null), TourShiftsFixture.Settings, TimeProvider.System);
        // 0.1 m apart, so the separation rule would refuse too; the duplicate POI is the error Staff must see.
        var error = await Record.ExceptionAsync(() => handler.Handle(new SaveRouteRevisionCommand(Guid.NewGuid(), null, Draft(0m, 0m, Library, Lab, renamed)), default));
        var conflict = Assert.IsType<ConflictException>(error);
        Assert.Equal("ROUTE_DUPLICATE_POI", conflict.Code);
        Assert.Equal("POI Thư viện mới đã có trong tuyến. Mỗi POI chỉ được dùng một lần.", conflict.Message);
    }

    [Fact]
    public async Task Different_POIs_pass_the_duplicate_rule() =>
        Assert.Null(await Save(Draft(0m, 0m, Library, Lab)));

    private static RoutePoiRevisionEvidence Poi(string name, decimal x, decimal y, Guid? proposalId = null)
    {
        var fingerprint = Guid.NewGuid().ToByteArray();
        var revision = new PoiProposalRevision { Id = Guid.NewGuid(), ProposalId = proposalId ?? Guid.NewGuid(), MapVersionId = Map.Id, Name = name,
            X = x, Y = y, NavigationFingerprint = fingerprint };
        var verification = new PoiVerificationRecord { Id = Guid.NewGuid(), MapVersionId = Map.Id, ResultCode = "PASS", NavigationFingerprint = fingerprint };
        var evidence = new RoutePoiRevisionEvidence(revision, verification);
        Registry[revision.Id] = evidence;
        return evidence;
    }

    private static IRouteRevisionRepository RouteRepository() => Proxy<IRouteRevisionRepository>((method, args) => method.Name switch
    {
        nameof(IRouteRevisionRepository.LockRequestAsync) => Task.CompletedTask,
        nameof(IRouteRevisionRepository.FindRequestAsync) => Task.FromResult<RouteRevision?>(null),
        nameof(IRouteRevisionRepository.GetMapAsync) => Task.FromResult<MapVersion?>(Map),
        nameof(IRouteRevisionRepository.FindPoiRevisionsAsync) => Task.FromResult<IReadOnlyList<PoiProposalRevision>>([]),
        nameof(IRouteRevisionRepository.LockPoiProposalsAsync) => Task.FromResult<IReadOnlyDictionary<Guid, PoiProposal>>(new Dictionary<Guid, PoiProposal>()),
        nameof(IRouteRevisionRepository.GetPoiEvidenceAsync) => Task.FromResult(Evidence((IReadOnlyCollection<Guid>)args[0]!)),
        nameof(IRouteRevisionRepository.GetApprovedNarrationsAsync) => Task.FromResult<IReadOnlyList<PoiNarrationRevision>>(
            ((IReadOnlyCollection<Guid>)args[0]!).Select(proposalId => new PoiNarrationRevision
            {
                Id = Guid.NewGuid(), ProposalId = proposalId, RevisionNumber = 1, State = "APPROVED", NarrationText = "Thuyết minh."
            }).ToArray()),
        nameof(IRouteRevisionRepository.GetEffectivePoiVerificationAsync) => Task.FromResult<PoiVerificationRecord?>(
            Known.Single(e => e.Revision.ProposalId == (Guid)args[0]! && e.Revision.NavigationFingerprint.SequenceEqual((byte[])args[1]!)).Verification),
        // ADR-0083: every start pose these tests use is a verified POI of its own, so only the distance rules decide.
        nameof(IRouteRevisionRepository.FindPoiEvidenceAtPoseAsync) => Task.FromResult<IReadOnlyList<RoutePoiRevisionEvidence>>(
            [StartPoi((decimal)args[1]!, (decimal)args[2]!, (decimal)args[3]!)]),
        nameof(IRouteRevisionRepository.FindPoiProposalsAsync) => Task.FromResult<IReadOnlyList<PoiProposal>>([]),
        _ => throw new NotImplementedException(method.Name)
    });

    private static RoutePoiRevisionEvidence StartPoi(decimal x, decimal y, decimal yaw)
    {
        var fingerprint = Guid.NewGuid().ToByteArray();
        return new(new PoiProposalRevision { Id = Guid.NewGuid(), ProposalId = Guid.NewGuid(), MapVersionId = Map.Id, Name = "Bãi đỗ",
                X = x, Y = y, Yaw = yaw, NavigationFingerprint = fingerprint },
            new PoiVerificationRecord { Id = Guid.NewGuid(), MapVersionId = Map.Id, ResultCode = "PASS", NavigationFingerprint = fingerprint });
    }

    private static IEnumerable<RoutePoiRevisionEvidence> Known => Registry.Values;

    private static IReadOnlyList<RoutePoiRevisionEvidence> Evidence(IReadOnlyCollection<Guid> ids) =>
        ids.Select(id => Registry[id]).ToArray();

    private static IMapVersionRepository MapRepository() => Proxy<IMapVersionRepository>((method, _) => method.Name switch
    {
        nameof(IMapVersionRepository.LockMapPreparationStateAsync) => Task.CompletedTask,
        nameof(IMapVersionRepository.IsMapVersionRetiredAsync) => Task.FromResult(false),
        nameof(IMapVersionRepository.ListDeploymentChecksForMapAsync) => Task.FromResult<IReadOnlyList<MapDeploymentCheck>>([new MapDeploymentCheck
        {
            Id = Guid.NewGuid(), MapVersionId = Map.Id, RobotId = Guid.NewGuid(), Robot = new Robot { SourceType = "PHYSICAL" },
            PackageSha256 = new byte[32], LocalizationPassed = true, DisplayPassed = true, CheckedAt = DateTimeOffset.UtcNow
        }]),
        _ => throw new NotImplementedException(method.Name)
    });

    private static T Proxy<T>(Func<MethodInfo, object?[], object?> handler) where T : class
    {
        var proxy = DispatchProxy.Create<T, StubProxy>();
        ((StubProxy)(object)proxy).Handler = handler;
        return proxy;
    }

    public class StubProxy : DispatchProxy
    {
        internal Func<MethodInfo, object?[], object?> Handler { get; set; } = null!;
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            Handler(targetMethod ?? throw new InvalidOperationException("Missing method metadata."), args ?? []);
    }
}
