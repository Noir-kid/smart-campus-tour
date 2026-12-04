using System.Reflection;
using SmartCampus.Application.Common.Abstractions.Persistence;
using SmartCampus.Application.Common.Exceptions;
using SmartCampus.Application.Features.MapPoi;
using SmartCampus.Application.Features.Routes;
using SmartCampus.Domain.Entities;

namespace SmartCampus.UnitTests;

/// <summary>ADR-0083: the start of a route is a POI Technical verified, not one of its stops, with no narration needed.</summary>
public sealed class RouteStartPoiTests
{
    private static readonly MapVersion Map = new() { Id = Guid.NewGuid(), PackageSha256 = new byte[32] };
    private static readonly RoutePoiRevisionEvidence Library = Poi("Thư viện", 2m, 2m);
    private static readonly RoutePoiRevisionEvidence Lab = Poi("Phòng lab", 4m, 2m);

    [Fact]
    public async Task A_start_that_is_no_POI_is_refused()
    {
        var error = await Save(Draft(0m, 0m), atStart: []);
        Assert.Equal(RouteStartPoi.NotVerifiedCode, error?.Code);
    }

    [Theory]
    [InlineData("FAIL")]
    [InlineData("PENDING")]
    public async Task A_start_POI_without_an_effective_PASS_is_refused(string result)
    {
        var error = await Save(Draft(0m, 0m), atStart: [Poi("Bãi đỗ", 0m, 0m, result: result)]);
        Assert.Equal(RouteStartPoi.NotVerifiedCode, error?.Code);
    }

    [Fact]
    public async Task A_start_POI_verified_on_another_map_is_refused()
    {
        var error = await Save(Draft(0m, 0m), atStart: [Poi("Bãi đỗ", 0m, 0m, mapId: Guid.NewGuid())]);
        Assert.Equal(RouteStartPoi.NotVerifiedCode, error?.Code);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_discarded_or_retired_start_POI_is_refused(bool discarded)
    {
        var parking = Poi("Bãi đỗ", 0m, 0m);
        var proposal = new PoiProposal { Id = parking.Revision.ProposalId };
        if (discarded) proposal.DiscardedAt = DateTimeOffset.UtcNow; else proposal.RetiredAt = DateTimeOffset.UtcNow;
        var error = await Save(Draft(0m, 0m), atStart: [parking], proposals: [proposal]);
        Assert.Equal(RouteStartPoi.NotVerifiedCode, error?.Code);
    }

    [Fact]
    public async Task A_stop_cannot_be_the_start()
    {
        var error = await Save(Draft(Library.Revision.X, Library.Revision.Y), atStart: [Library]);
        Assert.Equal(RouteStartPoi.IsStopCode, error?.Code);
        Assert.Contains("Thư viện", error!.Message);
    }

    [Fact]
    public async Task A_verified_start_POI_passes_and_needs_no_narration()
    {
        var parking = Poi("Bãi đỗ", 0m, 0m);
        var narrationAskedFor = new List<Guid>();
        Assert.Null(await Save(Draft(0m, 0m), atStart: [parking], narrationAskedFor: narrationAskedFor));
        Assert.DoesNotContain(parking.Revision.ProposalId, narrationAskedFor);
        Assert.Contains(Library.Revision.ProposalId, narrationAskedFor);
    }

    [Fact]
    public async Task Submit_and_test_runs_refuse_a_revision_whose_start_is_no_longer_a_verified_POI()
    {
        var revision = new RouteRevision { Id = Guid.NewGuid(), MapVersionId = Map.Id, StartX = 0m, StartY = 0m, StartYaw = 0m };
        var error = await Assert.ThrowsAsync<ConflictException>(() =>
            RouteStartPoi.EnsureStillVerifiedAsync(RouteRepository([Poi("Bãi đỗ", 0m, 0m, result: "FAIL")], [], []), revision, default));
        Assert.Equal(RouteStartPoi.NotVerifiedCode, error.Code);
        await RouteStartPoi.EnsureStillVerifiedAsync(RouteRepository([Poi("Bãi đỗ", 0m, 0m)], [], []), revision, default);
    }

    private static RouteRevisionDraftInput Draft(decimal startX, decimal startY) =>
        new(Guid.NewGuid(), 0, "Tuyến thử", null, Map.Id, startX, startY, 0m, "LAST_POI", null, null, null,
            [new(Library.Revision.Id, 30, [new("FRONT", 30)]), new(Lab.Revision.Id, 30, [new("FRONT", 30)])]);

    /// <summary>The start conflict, or null when the handler got past the start rule.</summary>
    private static async Task<ConflictException?> Save(RouteRevisionDraftInput draft, IReadOnlyList<RoutePoiRevisionEvidence> atStart,
        IReadOnlyList<PoiProposal>? proposals = null, List<Guid>? narrationAskedFor = null)
    {
        var handler = new SaveRouteRevisionHandler(RouteRepository(atStart, proposals ?? [], narrationAskedFor ?? []), MapRepository(),
            new MapPoiSettings(null), new RouteRuleSettings(null, null), TourShiftsFixture.Settings, TimeProvider.System);
        try
        {
            await handler.Handle(new SaveRouteRevisionCommand(Guid.NewGuid(), null, draft), default);
        }
        catch (ConflictException error) when (error.Code is RouteStartPoi.NotVerifiedCode or RouteStartPoi.IsStopCode)
        {
            return error;
        }
        catch (Exception error) when (error is not NotImplementedException and not ConflictException)
        {
            // The stub map has no package, so a later step fails; that proves the start rule let it through.
        }
        return null;
    }

    private static RoutePoiRevisionEvidence Poi(string name, decimal x, decimal y, string result = "PASS", Guid? mapId = null)
    {
        var fingerprint = Guid.NewGuid().ToByteArray();
        var revision = new PoiProposalRevision { Id = Guid.NewGuid(), ProposalId = Guid.NewGuid(), MapVersionId = Map.Id, Name = name,
            RevisionNumber = 1, X = x, Y = y, Yaw = 0m, NavigationFingerprint = fingerprint };
        var verification = new PoiVerificationRecord { Id = Guid.NewGuid(), MapVersionId = mapId ?? Map.Id, ResultCode = result,
            NavigationFingerprint = fingerprint };
        return new RoutePoiRevisionEvidence(revision, verification);
    }

    private static IRouteRevisionRepository RouteRepository(IReadOnlyList<RoutePoiRevisionEvidence> atStart,
        IReadOnlyList<PoiProposal> proposals, List<Guid> narrationAskedFor)
    {
        RoutePoiRevisionEvidence[] stops = [Library, Lab];
        return Proxy<IRouteRevisionRepository>((method, args) => method.Name switch
        {
            nameof(IRouteRevisionRepository.LockRequestAsync) => Task.CompletedTask,
            nameof(IRouteRevisionRepository.FindRequestAsync) => Task.FromResult<RouteRevision?>(null),
            nameof(IRouteRevisionRepository.GetMapAsync) => Task.FromResult<MapVersion?>(Map),
            nameof(IRouteRevisionRepository.FindPoiRevisionsAsync) => Task.FromResult<IReadOnlyList<PoiProposalRevision>>([]),
            nameof(IRouteRevisionRepository.LockPoiProposalsAsync) => Task.FromResult<IReadOnlyDictionary<Guid, PoiProposal>>(new Dictionary<Guid, PoiProposal>()),
            nameof(IRouteRevisionRepository.GetPoiEvidenceAsync) => Task.FromResult<IReadOnlyList<RoutePoiRevisionEvidence>>(
                stops.Where(stop => ((IReadOnlyCollection<Guid>)args[0]!).Contains(stop.Revision.Id)).ToArray()),
            nameof(IRouteRevisionRepository.GetEffectivePoiVerificationAsync) => Task.FromResult<PoiVerificationRecord?>(
                stops.Single(stop => stop.Revision.ProposalId == (Guid)args[0]!).Verification),
            nameof(IRouteRevisionRepository.GetApprovedNarrationsAsync) => Task.FromResult<IReadOnlyList<PoiNarrationRevision>>(
                ((IReadOnlyCollection<Guid>)args[0]!).Select(proposalId =>
                {
                    narrationAskedFor.Add(proposalId);
                    return new PoiNarrationRevision { Id = Guid.NewGuid(), ProposalId = proposalId, RevisionNumber = 1, State = "APPROVED", NarrationText = "Thuyết minh." };
                }).ToArray()),
            nameof(IRouteRevisionRepository.FindPoiEvidenceAtPoseAsync) => Task.FromResult<IReadOnlyList<RoutePoiRevisionEvidence>>(
                atStart.Where(e => e.Revision.X == (decimal)args[1]! && e.Revision.Y == (decimal)args[2]! && e.Revision.Yaw == (decimal)args[3]!).ToArray()),
            nameof(IRouteRevisionRepository.FindPoiProposalsAsync) => Task.FromResult<IReadOnlyList<PoiProposal>>(
                proposals.Where(p => ((IReadOnlyCollection<Guid>)args[0]!).Contains(p.Id)).ToArray()),
            _ => throw new NotImplementedException(method.Name)
        });
    }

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
