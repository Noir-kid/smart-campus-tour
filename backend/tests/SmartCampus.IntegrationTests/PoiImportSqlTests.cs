using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SmartCampus.Application;
using SmartCampus.Application.Common.Exceptions;
using SmartCampus.Application.Features.FleetSync;
using SmartCampus.Application.Features.MapPoi;
using SmartCampus.Application.Features.Routes;
using SmartCampus.Domain.Entities;
using SmartCampus.Infrastructure;
using SmartCampus.Infrastructure.Persistence;

namespace SmartCampus.IntegrationTests;

public sealed partial class PoiImportSqlTests
{
    private const string Robot = "amr_import";

    [SchemaV11Fact]
    public async Task Preview_ReportsEachFile_AndWritesNothing()
    {
        await using var h = await Harness.Create();

        var preview = await h.Preview(File("a.yaml", "POI_A"), File("b.yaml", "POI_B", mapYaml: "other.yaml"));

        Assert.False(preview.CanImport);
        Assert.Equal(PoiImportActions.Create, preview.Files[0].Action);
        Assert.Equal(1.5m, preview.Files[0].X);
        Assert.True(preview.Files[0].Verified);
        Assert.Equal("MAP_YAML_MISMATCH", preview.Files[1].ErrorCode);
        Assert.Contains("other.yaml", preview.Files[1].ErrorMessage);
        await h.AssertNothingImported();
    }

    [SchemaV11Fact]
    public async Task Preview_ReturnsEveryValidationCode()
    {
        await using var h = await Harness.Create();

        var preview = await h.Preview(
            File("map.yaml", "A1", mapYaml: "other.yaml"),
            File("frame.yaml", "A2", frame: "odom"),
            File("yaw.yaml", "A3", quaternion: "{x: 0, y: 0, z: 0.7071, w: 0.7071}"),
            File("wall.yaml", "A4", x: 0.5m, y: 0.5m),
            File("outside.yaml", "A5", x: 90m),
            File("twin1.yaml", "A6"),
            File("twin2.yaml", "A6", x: 2.5m),
            new PoiImportUpload("note.txt", [1]),
            new PoiImportUpload("big.yaml", new byte[PoiCaptureFileParser.MaxFileBytes + 1]));

        Assert.Equal(
            ["MAP_YAML_MISMATCH", "FRAME_MISMATCH", "YAW_QUATERNION_MISMATCH", "POSE_NOT_FREE", "POSE_NOT_FREE",
             "DUPLICATE_SOURCE_ID", "DUPLICATE_SOURCE_ID", "INVALID_FILE_TYPE", "FILE_TOO_LARGE"],
            preview.Files.Select(file => file.ErrorCode));
        Assert.All(preview.Files, file => Assert.False(string.IsNullOrWhiteSpace(file.ErrorMessage)));
    }

    [SchemaV11Fact]
    public async Task VerifiedFile_CreatesAnHonestPoseCaptureRecord_WithRawEvidenceAndAudit()
    {
        await using var h = await Harness.Create();
        var file = File("poi_a.yaml", "POI_A", name: "POI tạm");

        var result = await h.Import([file]);

        var proposalId = Assert.Single(result.CreatedProposalIds);
        await using var db = h.Context();
        var proposal = await db.PoiProposals.AsNoTracking().SingleAsync();
        Assert.Equal(proposalId, proposal.Id);
        Assert.Equal("POI_A", proposal.SourcePoiId);
        Assert.Equal("pilot", proposal.SourceAreaKey);
        Assert.Equal(h.TechnicalId, proposal.CreatedByUserId);

        var revision = await db.PoiProposalRevisions.AsNoTracking().SingleAsync();
        Assert.Equal("POI tạm", revision.Name);
        Assert.Equal("FRONT", revision.CameraPreset);
        Assert.Null(revision.NarrationText);
        Assert.Equal(1.5m, revision.X);
        Assert.Equal(1, await db.PoiProposalSubmissions.CountAsync());

        var record = await db.PoiVerificationRecords.AsNoTracking().SingleAsync();
        Assert.Equal("PASS", record.ResultCode);
        Assert.Equal("POSE_CAPTURE", record.VerificationMethod);
        Assert.Null(record.Reached);
        Assert.Null(record.Stopped);
        Assert.Null(record.LocalizationPassed);
        Assert.Null(record.CameraPresetConfirmed);
        Assert.Equal(h.TechnicalId, record.CheckedByUserId);
        Assert.Equal(file.Content, record.SourceFileContent);
        Assert.Equal(SHA256.HashData(file.Content), record.SourceFileSha256);
        Assert.Contains(Harness.Note, record.EvidenceNote);
        Assert.Contains("poi_a.yaml", record.EvidenceNote);

        var actions = await db.AuditLogs.AsNoTracking().Where(audit => audit.ActorUserId == h.TechnicalId).Select(audit => audit.Action).ToArrayAsync();
        Assert.Contains("POI_POSE_IMPORT_COMPLETED", actions);
        Assert.Contains("POI_PROPOSAL_CREATED", actions);
        Assert.Contains("POI_POSE_CAPTURE_VERIFIED", actions);
    }

    [SchemaV11Fact]
    public async Task OneBadFile_ImportsNothing_AndNamesTheFile()
    {
        await using var h = await Harness.Create();

        var error = await Assert.ThrowsAsync<ConflictException>(() =>
            h.Import([File("good.yaml", "POI_A"), File("bad.yaml", "POI_B", frame: "odom")]));

        Assert.Equal("POI_IMPORT_INVALID", error.Code);
        Assert.Contains("FRAME_MISMATCH", Assert.Single(error.FieldErrors!["bad.yaml"]));
        await h.AssertNothingImported();
    }

    [SchemaV11Fact]
    public async Task ZipUpload_ImportsItsFiles()
    {
        await using var h = await Harness.Create();
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var file in new[] { File("a.yaml", "POI_A"), File("b.yaml", "POI_B", verified: false) })
            {
                using var entry = archive.CreateEntry(file.FileName).Open();
                entry.Write(file.Content);
            }

        var result = await h.Import([new PoiImportUpload("poi.zip", stream.ToArray())]);

        Assert.Equal(2, result.CreatedProposalIds.Count);
    }

    [SchemaV11Fact]
    public async Task Retry_ReturnsTheSameResult_AndAReusedRequestIdWithOtherContentConflicts()
    {
        await using var h = await Harness.Create();
        var request = Guid.NewGuid();
        var file = File("a.yaml", "POI_A");

        var first = await h.Import([file], request);
        var retry = await h.Import([file], request);

        Assert.Equal(first.CreatedProposalIds, retry.CreatedProposalIds);
        Assert.Equal(first.Files.Select(item => item.ProposalRevisionId), retry.Files.Select(item => item.ProposalRevisionId));
        await h.AssertCounts(proposals: 1, revisions: 1, verifications: 1);
        var conflict = await Assert.ThrowsAsync<ConflictException>(() => h.Import([File("a.yaml", "POI_B")], request));
        Assert.Equal("IDEMPOTENCY_CONFLICT", conflict.Code);
    }

    [SchemaV11Fact]
    public async Task SameFileOnTheSameMap_IsNoChange_EvenAfterTheRobotMovedOff()
    {
        await using var h = await Harness.Create();
        var file = File("a.yaml", "POI_A");
        var first = await h.Import([file]);
        await h.RecordDeployment(passed: false);

        Assert.Equal(PoiImportActions.NoChange, Assert.Single((await h.Preview(file)).Files).Action);
        var again = await h.Import([file]);

        var imported = Assert.Single(again.Files);
        Assert.Equal(PoiImportActions.NoChange, imported.Action);
        Assert.Equal(first.Files[0].ProposalRevisionId, imported.ProposalRevisionId);
        Assert.Empty(again.CreatedProposalIds);
        Assert.Empty(again.UpdatedProposalIds);
        await h.AssertCounts(proposals: 1, revisions: 1, verifications: 1);
    }

    [SchemaV11Fact]
    public async Task SameSourceId_AddsARevision_AndKeepsStaffContent()
    {
        await using var h = await Harness.Create();
        var created = await h.Import([File("a.yaml", "POI_A")]);
        var proposalId = created.CreatedProposalIds[0];
        await h.AddStaffContent(proposalId, "Thư viện", "Đây là thư viện.");

        var moved = File("a2.yaml", "poi_a", x: 2.5m, name: "Tên trong tệp");
        Assert.Equal(PoiImportActions.NewRevision, Assert.Single((await h.Preview(moved)).Files).Action);
        var updated = await h.Import([moved]);

        Assert.Equal([proposalId], updated.UpdatedProposalIds);
        await using var db = h.Context();
        Assert.Equal(1, await db.PoiProposals.CountAsync());
        var current = await db.PoiProposalRevisions.AsNoTracking().OrderByDescending(item => item.RevisionNumber).FirstAsync();
        Assert.Equal(3, current.RevisionNumber);
        Assert.Equal(2.5m, current.X);
        Assert.Equal("Thư viện", current.Name);
        // ADR-0060: import no longer copies narration to the revision; the approved narration stays on the POI.
        Assert.Null(current.NarrationText);
        var view = await h.Send(new GetPoiProposalQuery(proposalId));
        Assert.Equal("PASS", view.Revision.NavigationStatus);
        Assert.Equal(current.Id, view.Revision.VerificationSourceRevisionId);
        Assert.Equal(1, view.Narration!.Approved!.RevisionNumber);
    }

    [SchemaV11Fact]
    public async Task UnverifiedFile_GoesToTheManualQueue_WithoutAnyRecord()
    {
        await using var h = await Harness.Create();

        var result = await h.Import([File("a.yaml", "POI_A", verified: false)]);

        await h.AssertCounts(proposals: 1, revisions: 1, verifications: 0);
        var queued = Assert.Single(await h.Send(new ListPoiVerificationQueueQuery(h.MapId)));
        Assert.Equal(result.CreatedProposalIds[0], queued.ProposalId);
        Assert.Equal("POI_A", queued.SourcePoiId);

        var manual = await h.Send(new RecordPoiVerificationCommand(h.TechnicalId, queued.ProposalId, 1, new(Guid.NewGuid(), 1, queued.RowVersion, Robot,
            "PASS", true, true, true, true, null, "Kiểm tra tại chỗ.")));
        Assert.Equal("MANUAL_CHECK", manual.VerificationMethod);
        Assert.True(manual.Reached);
        Assert.Null(manual.SourceFileSha256);
    }

    [SchemaV11Fact]
    public async Task NeverPassedPoi_IsDiscarded_LeavesListsAndQueue_KeepsHistory_AndRefusesLaterWrites()
    {
        await using var h = await Harness.Create();
        var proposalId = (await h.Import([File("a.yaml", "POI_A", verified: false)])).CreatedProposalIds[0];
        var kept = (await h.Import([File("b.yaml", "POI_B", verified: false)])).CreatedProposalIds[0];
        var before = await h.Send(new GetPoiProposalQuery(proposalId));
        Assert.True(before.CanDiscard);

        var discarded = await h.Send(new DiscardPoiProposalCommand(h.StaffId, proposalId, new(before.CurrentRevision, before.RowVersion)));

        Assert.NotNull(discarded.DiscardedAt);
        Assert.False(discarded.CanDiscard);
        Assert.Equal([kept], (await h.Send(new ListPoiProposalsQuery(h.MapId))).Select(item => item.Id));
        Assert.Equal([kept], (await h.Send(new ListPoiVerificationQueueQuery(h.MapId))).Select(item => item.ProposalId));
        Assert.Single((await h.Send(new GetPoiHistoryQuery(proposalId))).Revisions);
        await h.AssertCounts(proposals: 2, revisions: 2, verifications: 0);
        PoiProposal row;
        await using (var db = h.Context())
        {
            row = await db.PoiProposals.AsNoTracking().SingleAsync(item => item.Id == proposalId);
            Assert.Equal(h.StaffId, row.DiscardedByUserId);
            Assert.Equal(1, await db.AuditLogs.CountAsync(audit => audit.Action == "POI_PROPOSAL_DISCARDED" && audit.EntityId == proposalId.ToString()));
            Assert.Equal(1, await db.PoiImportReceipts.CountAsync(receipt => receipt.ProposalId == proposalId));
        }

        // A retry of the same discard answers with the same result and writes nothing more.
        var retried = await h.Send(new DiscardPoiProposalCommand(h.StaffId, proposalId, new(before.CurrentRevision, before.RowVersion)));
        Assert.Equal(row.DiscardedAt, retried.DiscardedAt);
        Assert.Equal(Convert.ToBase64String(row.RowVersion), retried.RowVersion);
        await using (var db = h.Context())
            Assert.Equal(1, await db.AuditLogs.CountAsync(audit => audit.Action == "POI_PROPOSAL_DISCARDED"));

        var verify = await Assert.ThrowsAsync<ConflictException>(() => h.Send(new RecordPoiVerificationCommand(h.TechnicalId, proposalId, 1,
            new(Guid.NewGuid(), 1, discarded.RowVersion, Robot, "PASS", true, true, true, true, null, "Kiểm tra tại chỗ."))));
        Assert.Equal("POI_PROPOSAL_DISCARDED", verify.Code);
        var revise = await Assert.ThrowsAsync<ConflictException>(() => h.AddStaffContent(proposalId, "Thư viện", "Đây là thư viện."));
        Assert.Equal("POI_PROPOSAL_DISCARDED", revise.Code);
        Assert.Equal("POI_PROPOSAL_DISCARDED", Assert.Single((await h.Preview(File("a2.yaml", "poi_a", x: 2.5m))).Files).ErrorCode);
    }

    [SchemaV11Fact]
    public async Task PoiWithAnyPass_InNoRoute_CanBeDiscarded()
    {
        // ADR-0062 replaces the ADR-0051 "any PASS blocks discard" rule: what blocks it is a route revision using the POI.
        await using var h = await Harness.Create();
        var proposalId = (await h.Import([File("a.yaml", "POI_A")])).CreatedProposalIds[0];
        var moved = await h.Send(new GetPoiProposalQuery(proposalId));
        var revision = moved.Revision;
        moved = await h.Send(new CreatePoiRevisionCommand(h.StaffId, proposalId, new(Guid.NewGuid(), moved.CurrentRevision, moved.RowVersion,
            new(h.MapId, revision.Name, revision.Purpose, null, 2.5m, revision.Y, revision.Yaw, revision.CameraPreset))));
        Assert.Equal("NOT_CHECKED", moved.Revision.NavigationStatus);
        Assert.True(moved.CanDiscard);
        Assert.False(moved.CanRetire);
        Assert.True(Assert.Single(await h.Send(new ListPoiProposalsQuery(h.MapId))).CanDiscard);

        var discarded = await h.Send(new DiscardPoiProposalCommand(h.StaffId, proposalId, new(moved.CurrentRevision, moved.RowVersion)));

        Assert.NotNull(discarded.DiscardedAt);
        await using var db = h.Context();
        Assert.Equal(1, await db.AuditLogs.CountAsync(audit => audit.Action == "POI_PROPOSAL_DISCARDED"));
    }

    [SchemaV11Fact]
    public async Task UnverifiedFile_DoesNotNeedTheRobotOnThisMap()
    {
        await using var h = await Harness.Create();
        await h.RecordDeployment(passed: false, robot: "amr_backup");
        await h.RecordDeployment(passed: true, robot: "amr_backup");
        await h.RecordDeployment(passed: false);

        var preview = await h.Preview(File("a.yaml", "POI_A", verified: false), File("b.yaml", "POI_B"));

        Assert.Equal(PoiImportActions.Create, preview.Files[0].Action);
        // ADR-0066: a verified file with a robot not ready on the map no longer fails; it waits in the verification queue.
        Assert.Equal(PoiImportActions.Create, preview.Files[1].Action);
        Assert.Null(preview.Files[1].ErrorCode);
        Assert.False(preview.Files[1].Verified);
        Assert.True(preview.CanImport);
        Assert.False(preview.RobotReadiness.Ready);
        Assert.Equal("ROBOT_DEPLOYMENT_CHECK_REQUIRED", preview.RobotReadiness.Code);
    }

    [SchemaV11Fact]
    public async Task IneligibleMap_BlocksEveryFile()
    {
        await using var h = await Harness.Create(deployed: false);

        var preview = await h.Preview(File("a.yaml", "POI_A", verified: false));

        Assert.Equal("TECHNICAL_CHECK_PENDING", Assert.Single(preview.Files).ErrorCode);
    }

    [SchemaV11Fact]
    public async Task ContentOnlyRevision_KeepsThePoseCapturePass_AndARouteNeedsApprovedNarration()
    {
        await using var h = await Harness.Create();
        var proposalId = (await h.Import([File("a.yaml", "POI_A")])).CreatedProposalIds[0];

        var noNarration = await h.Send(new GetPoiProposalQuery(proposalId));
        Assert.Equal("PASS", noNarration.Revision.NavigationStatus);
        Assert.Equal("POSE_CAPTURE", noNarration.Revision.VerificationMethod);
        Assert.Equal("POI_A", noNarration.SourcePoiId);
        // ADR-0060: a passed POI without approved narration cannot join a route; the message names the POI.
        var rejected = await Assert.ThrowsAsync<ConflictException>(() => h.SaveRoute(noNarration.Revision.Id));
        Assert.Equal("POI_NARRATION_NOT_APPROVED", rejected.Code);
        Assert.Contains("chưa có thuyết minh đã duyệt", rejected.Message);

        var content = await h.AddStaffContent(proposalId, "Thư viện", "Đây là thư viện.");

        Assert.Equal("PASS", content.Revision.NavigationStatus);
        Assert.Equal("POSE_CAPTURE", content.Revision.VerificationMethod);
        Assert.Equal(noNarration.Revision.NavigationFingerprint, content.Revision.NavigationFingerprint);
        Assert.Equal(1, content.Narration!.Approved!.RevisionNumber);
        var route = await h.SaveRoute(content.Revision.Id);
        Assert.Equal("Đây là thư viện.", route.Stops[0].NarrationText);
        // ADR-0061: each stop names its POI, on save and on read.
        Assert.Equal(proposalId, route.Stops[0].PoiProposalId);
        var read = await h.Send(new GetRouteRevisionQuery(route.RouteId, null, false));
        Assert.Equal(proposalId, read.Stops[0].PoiProposalId);
        Assert.Equal(content.Revision.Id, read.Stops[0].PoiRevisionId);
    }

    // ADR-0061: two revisions of one POI in a route, which only the revision-id check let through before.
    [SchemaV11Fact]
    public async Task TwoRevisionsOfOnePoi_InOneRoute_AreRefused()
    {
        await using var h = await Harness.Create();
        var proposalId = (await h.Import([File("a.yaml", "POI_A", x: 1.5m, y: 2.5m)])).CreatedProposalIds[0];
        var older = await h.AddStaffContent(proposalId, "Thư viện", "Đây là thư viện.");
        var newer = await h.AddStaffContent(proposalId, "Thư viện mới", "Đây là thư viện.");
        Assert.NotEqual(older.Revision.Id, newer.Revision.Id);

        var error = await Assert.ThrowsAsync<ConflictException>(() => h.Send(new SaveRouteRevisionCommand(h.StaffId, null,
            new(Guid.NewGuid(), 0, "Tuyến trùng", null, h.MapId, 3.5m, 3.5m, 0m, "LAST_POI", null, null, null,
                [new(older.Revision.Id, 30, [new("FRONT", 10)]), new(newer.Revision.Id, 30, [new("FRONT", 10)])]))));
        Assert.Equal("ROUTE_DUPLICATE_POI", error.Code);
        Assert.Equal("POI Thư viện mới đã có trong tuyến. Mỗi POI chỉ được dùng một lần.", error.Message);
    }

    [SchemaV11Fact]
    public async Task NewerFail_SupersedesThePoseCapturePass_AndMovingRequiresANewCheck()
    {
        await using var h = await Harness.Create();
        var proposalId = (await h.Import([File("a.yaml", "POI_A")])).CreatedProposalIds[0];
        var content = await h.AddStaffContent(proposalId, "Thư viện", "Đây là thư viện.");
        var submitted = await h.Send(new SubmitPoiProposalCommand(h.StaffId, proposalId, new(Guid.NewGuid(), 2, content.RowVersion)));

        await h.Send(new RecordPoiVerificationCommand(h.TechnicalId, proposalId, 2, new(Guid.NewGuid(), 2, submitted.RowVersion, Robot,
            "FAIL", false, true, true, true, "Robot không tới được điểm này.", "Kiểm tra tại chỗ.")));

        var failed = await h.Send(new GetPoiProposalQuery(proposalId));
        Assert.Equal("FAIL", failed.Revision.NavigationStatus);
        Assert.Equal("MANUAL_CHECK", failed.Revision.VerificationMethod);
        var stale = await Assert.ThrowsAsync<ConflictException>(() => h.SaveRoute(failed.Revision.Id));
        Assert.Equal("POI_VERIFICATION_REQUIRED", stale.Code);

        var moved = await h.Send(new CreatePoiRevisionCommand(h.StaffId, proposalId, new(Guid.NewGuid(), 2, failed.RowVersion,
            new(h.MapId, "Thư viện", "Nhập từ tệp", null, 2.5m, 1.5m, 0m, "FRONT"))));
        Assert.Equal("NOT_CHECKED", moved.Revision.NavigationStatus);
    }

    [SchemaV11Fact]
    public async Task ClearanceFailure_IsShownPerFileInPreview_AndImportRefusesTheWholeSet()
    {
        await using var h = await Harness.Create();
        var nearWall = File("near.yaml", "POI_NEAR", x: 1.1m, y: 0.5m);
        var open = File("open.yaml", "POI_OPEN");

        var preview = await h.Preview(nearWall, open);

        Assert.False(preview.CanImport);
        Assert.Equal(MapPoiErrorCodes.PoseClearanceInsufficient, preview.Files[0].ErrorCode);
        Assert.Equal(ClearanceMessage, preview.Files[0].ErrorMessage);
        Assert.Null(preview.Files[1].ErrorCode);
        var refused = await Assert.ThrowsAsync<ConflictException>(() => h.Import([nearWall, open]));
        Assert.Equal("POI_IMPORT_INVALID", refused.Code);
        Assert.Contains(ClearanceMessage, Assert.Single(refused.FieldErrors!["near.yaml"]));
        await h.AssertNothingImported();
    }

    [SchemaV11Fact]
    public async Task NewCapture_OfAPoiWithAnOlderCameraValue_IsRefusedUntilStaffPicksAValidOne()
    {
        await using var h = await Harness.Create();
        var proposalId = (await h.Import([File("a.yaml", "POI_A")])).CreatedProposalIds[0];
        await h.Database.ExecuteAsync($"UPDATE dbo.PoiProposalRevisions SET CameraPreset=N'HEAD_LEFT' WHERE ProposalId='{proposalId}';");
        var recapture = File("a2.yaml", "POI_A", x: 2.5m);

        var preview = await h.Preview(recapture);

        var file = Assert.Single(preview.Files);
        Assert.Equal(MapPoiErrorCodes.CameraPresetInvalid, file.ErrorCode);
        Assert.Contains(PoiCameraPresets.InvalidMessage, file.ErrorMessage);
        var refused = await Assert.ThrowsAsync<ConflictException>(() => h.Import([recapture]));
        Assert.Equal("POI_IMPORT_INVALID", refused.Code);
        await h.AssertCounts(1, 1, 1);

        var staffStillBlocked = await Assert.ThrowsAsync<ValidationException>(() => h.ReviseCamera(proposalId, "HEAD_LEFT"));
        Assert.Equal(MapPoiErrorCodes.CameraPresetInvalid, Assert.Single(staffStillBlocked.Errors).ErrorCode);
        var fixedCamera = await h.ReviseCamera(proposalId, "right");
        Assert.Equal("RIGHT", fixedCamera.Revision.CameraPreset);
        Assert.Equal(PoiImportActions.NewRevision, (await h.Import([recapture])).Files.Single().Action);
    }

    [SchemaV11Fact]
    public async Task HistoryIsNotRewritten_WhenARevisionHoldsAnOlderCameraValue()
    {
        await using var h = await Harness.Create();
        var proposalId = (await h.Import([File("a.yaml", "POI_A")])).CreatedProposalIds[0];
        await h.Database.ExecuteAsync($"UPDATE dbo.PoiProposalRevisions SET CameraPreset=N'HEAD_LEFT' WHERE ProposalId='{proposalId}';");

        var read = await h.Send(new GetPoiProposalQuery(proposalId));

        Assert.Equal("HEAD_LEFT", read.Revision.CameraPreset);
    }

    [SchemaV11Fact]
    public async Task StaffPose_TooCloseToAWall_IsRefusedOnCreateAndOnAMove()
    {
        await using var h = await Harness.Create();

        var created = await Assert.ThrowsAsync<ValidationException>(() => h.Send(new CreatePoiProposalCommand(h.StaffId, new(Guid.NewGuid(),
            new(h.MapId, "Sát tường", "Giới thiệu", null, 1.1m, 0.5m, 0m, "FRONT"), PoiTestNarration.Draft))));
        AssertClearanceFailure(created);

        var proposal = await h.Send(new CreatePoiProposalCommand(h.StaffId, new(Guid.NewGuid(),
            new(h.MapId, "Thoáng", "Giới thiệu", null, 2.5m, 2.5m, 0m, "front"), PoiTestNarration.Draft)));
        Assert.Equal("FRONT", proposal.Revision.CameraPreset);
        var moved = await Assert.ThrowsAsync<ValidationException>(() => h.Send(new CreatePoiRevisionCommand(h.StaffId, proposal.Id,
            new(Guid.NewGuid(), 1, proposal.RowVersion, new(h.MapId, "Thoáng", "Giới thiệu", null, 1.1m, 0.5m, 0m, "FRONT")))));
        AssertClearanceFailure(moved);
    }

    [SchemaV11Fact]
    public async Task RoutePose_TooCloseToAWall_IsRefusedForTheStart_AndTheEndCanOnlyReturnToIt()
    {
        await using var h = await Harness.Create();
        var poi = await h.ContentPoi("POI_A");

        // ADR-0083: the start must be a verified POI, and no POI can be placed this close to the wall.
        Assert.Equal(RouteStartPoi.NotVerifiedCode, (await Assert.ThrowsAsync<ConflictException>(() =>
            h.SaveRoute(poi, startX: 1.1m, startY: 0.5m, startPoi: false))).Code);
        AssertClearanceFailure(await Assert.ThrowsAsync<ValidationException>(() => h.Send(new CreatePoiProposalCommand(h.StaffId, new(Guid.NewGuid(),
            new(h.MapId, "Bãi đỗ sát tường", "Giới thiệu", null, 1.1m, 0.5m, 0m, "FRONT"), PoiTestNarration.Draft)))));
        // ADR-0065: a new save ends at the last POI or back at the start, so a separate end pose is refused first.
        Assert.Equal("ROUTE_END_POSE_NOT_START", (await Assert.ThrowsAsync<ConflictException>(() => h.SaveRoute(poi, endX: 1.1m, endY: 0.5m))).Code);
        Assert.Equal("ROUTE_END_POSE_NOT_START", (await Assert.ThrowsAsync<ConflictException>(() => h.SaveRoute(poi, endX: 3.5m, endY: 3.5m))).Code);

        var route = await h.SaveRoute(poi, endX: 2.5m, endY: 2.5m);
        Assert.Equal(("POSE", 2.5m, 2.5m), (route.EndMode, route.EndX, route.EndY));
    }

    [SchemaV11Fact]
    public async Task PosesThatPredateTheRule_KeepTheirPass_AndContentEditsStayPossible()
    {
        await using var h = await Harness.Create(clearanceMeters: 0.01m);
        var proposalId = (await h.Import([File("a.yaml", "POI_A", x: 1.1m, y: 0.5m)])).CreatedProposalIds[0];
        var earlierPoi = await h.AddStaffContent(proposalId, "Thư viện", "Đây là thư viện.");
        var route = await h.SaveRoute(earlierPoi.Revision.Id, startX: 1.1m, startY: 1.5m);

        h.UseClearance(0.30m);

        Assert.Equal("PASS", (await h.Send(new GetPoiProposalQuery(proposalId))).Revision.NavigationStatus);
        var edited = await h.AddStaffContent(proposalId, "Thư viện", "Nội dung mới.");
        Assert.Equal("PASS", edited.Revision.NavigationStatus);
        var nextRoute = await h.SaveRoute(edited.Revision.Id, startX: 1.1m, startY: 1.5m, routeId: route.RouteId, expectedRevision: 1);
        Assert.Equal(1.1m, nextRoute.StartX);

        AssertClearanceFailure(await Assert.ThrowsAsync<ValidationException>(() => h.Send(new CreatePoiRevisionCommand(h.StaffId, proposalId,
            new(Guid.NewGuid(), edited.CurrentRevision, edited.RowVersion, new(h.MapId, "Thư viện", "Giới thiệu", null, 1.15m, 0.5m, 0m, "FRONT"))))));
        // ADR-0083: a start that is no verified POI is refused before its clearance is measured.
        Assert.Equal(RouteStartPoi.NotVerifiedCode, (await Assert.ThrowsAsync<ConflictException>(() => h.SaveRoute(edited.Revision.Id,
            startX: 0.4m, startY: 1.25m, routeId: route.RouteId, expectedRevision: 2, startPoi: false))).Code);
    }

    [SchemaV11Fact]
    public async Task AVerificationOfASubmittedRevision_IsNotAPoseWrite()
    {
        await using var h = await Harness.Create(clearanceMeters: 0.01m);
        var proposalId = (await h.Import([File("a.yaml", "POI_A", x: 1.1m, y: 0.5m, verified: false)])).CreatedProposalIds[0];
        h.UseClearance(0.30m);
        var submitted = await h.Send(new GetPoiProposalQuery(proposalId));

        var result = await h.Send(new RecordPoiVerificationCommand(h.TechnicalId, proposalId, 1, new(Guid.NewGuid(), 1, submitted.RowVersion, Robot,
            "PASS", true, true, true, true, null, "Kiểm tra tại chỗ.")));

        Assert.Equal("PASS", result.ResultCode);
    }

    [SchemaV11Fact]
    public async Task MapPackage_IsRefusedTwiceInOneArea_RefusedWhileActiveElsewhere_AllowedAfterRetire_AndReplayReturnsTheOriginal()
    {
        await using var h = await Harness.Create();
        var requestId = Guid.NewGuid();
        var second = await h.UploadMap("pilot", "Pilot", Marked("v2"), requestId);
        Assert.Equal(2, second.VersionNumber);

        var duplicate = await Assert.ThrowsAsync<ConflictException>(() => h.UploadMap("pilot", "Pilot", Marked("v2"), Guid.NewGuid()));
        Assert.Equal("MAP_PACKAGE_DUPLICATE", duplicate.Code);
        Assert.Equal("Gói này đã được tải lên ở Pilot · v2.", duplicate.Message);
        var first = await Assert.ThrowsAsync<ConflictException>(() => h.UploadMap("pilot", "Pilot", MapPackage(), Guid.NewGuid()));
        Assert.Equal("Gói này đã được tải lên ở Pilot · v1.", first.Message);

        var replay = await h.UploadMap("pilot", "Pilot", Marked("v2"), requestId);
        Assert.Equal(second.Id, replay.Id);
        Assert.Equal(2, replay.VersionNumber);

        // Rule #4 (active cross-area uniqueness): uploading the same package to another area while active is refused.
        var crossAreaActive = await Assert.ThrowsAsync<ConflictException>(() => h.UploadMap("khac", "Khu khác", Marked("v2"), Guid.NewGuid()));
        Assert.Equal("MAP_PACKAGE_DUPLICATE", crossAreaActive.Code);
        Assert.Contains("Pilot", crossAreaActive.Message);
        Assert.Contains("v2", crossAreaActive.Message);

        // Retiring the active version in Pilot allows uploading the same package to Khu khác.
        var retiredPilot = await h.Send(new RetireMapVersionCommand(h.TechnicalId, second.Id, new("Ngừng dùng ở Pilot", second.RowVersion)));
        var elsewhere = await h.UploadMap("khac", "Khu khác", Marked("v2"), Guid.NewGuid());
        Assert.Equal(1, elsewhere.VersionNumber);
        Assert.Equal(second.PackageSha256, elsewhere.PackageSha256);

        // Reopening Pilot v2 while Khu khác v1 is active is refused.
        var reopenBlocked = await Assert.ThrowsAsync<ConflictException>(() =>
            h.Send(new ReopenMapVersionCommand(h.TechnicalId, second.Id, new(retiredPilot.RowVersion))));
        Assert.Equal("MAP_PACKAGE_DUPLICATE", reopenBlocked.Code);
        Assert.Contains("Khu khác", reopenBlocked.Message);
        Assert.Contains("v1", reopenBlocked.Message);

        // Retiring Khu khác v1 allows reopening Pilot v2.
        await h.Send(new RetireMapVersionCommand(h.TechnicalId, elsewhere.Id, new("Ngừng dùng ở Khu khác", elsewhere.RowVersion)));
        var reopenedPilot = await h.Send(new ReopenMapVersionCommand(h.TechnicalId, second.Id, new(retiredPilot.RowVersion)));
        Assert.Equal("ACTIVE", reopenedPilot.Status);

        await using var db = h.Context();
        Assert.Equal(3, await db.MapVersions.CountAsync());
    }

    private const string ClearanceMessage = "Điểm quá sát vật cản (cần trống bán kính 0,30 m).";

    // Investigation for "renaming Test_1 to B lost its PASS" (ADR-0061): the web reloads a POI from SQL and sends back
    // exactly what it read. A name-only revision built from those values must keep the fingerprint and so the PASS,
    // at the full precision the columns hold (X, Y decimal(10,4), Yaw decimal(9,6)), trailing zeros and every camera form.
    [SchemaV11Theory]
    [InlineData("2.5", "2.5", "0", "FRONT")]
    [InlineData("1.5333", "2.4667", "0.785398", "FRONT")]
    [InlineData("1.5556", "2.4444", "-1.570796", "LEFT")]
    [InlineData("2.1235", "2.9877", "3.141593", "RIGHT")]
    [InlineData("1.6667", "2.3333", "0.000001", "NONE")]
    [InlineData("1.7500", "2.2500", "1.000000", "SWEEP")]
    [InlineData("1.9", "2.1", "0.5", "sweep:60")]
    [InlineData("2.0001", "2.0002", "-0.000002", "ANGLE:30,-10")]
    [InlineData("2.4", "2.6", "0.1", "angle:12.5,3.5")]
    public async Task NameOnlyRevision_FromValuesReadBackFromSql_KeepsTheFingerprintAndThePass(string x, string y, string yaw, string camera)
    {
        await using var h = await Harness.Create();
        var created = await h.Send(new CreatePoiProposalCommand(h.StaffId, new(Guid.NewGuid(),
            new(h.MapId, "Test_1", "Giới thiệu", null, Number(x), Number(y), Number(yaw), camera), PoiTestNarration.Draft)));
        var submitted = await h.Send(new SubmitPoiProposalCommand(h.StaffId, created.Id, new(Guid.NewGuid(), 1, created.RowVersion)));
        await h.Send(new RecordPoiVerificationCommand(h.TechnicalId, created.Id, 1, new(Guid.NewGuid(), 1, submitted.RowVersion, Robot,
            "PASS", true, true, true, true, null, "Kiểm tra tại chỗ.")));

        await AssertRenameKeepsPass(h, created.Id);
    }

    [SchemaV11Theory]
    [InlineData("1.5333", "2.4667")]
    [InlineData("2.0001", "2.9999")]
    public async Task NameOnlyRevision_OfAnImportedPoi_FromValuesReadBackFromSql_KeepsThePass(string x, string y)
    {
        await using var h = await Harness.Create();
        var proposalId = (await h.Import([File("a.yaml", "POI_A", x: Number(x), y: Number(y))])).CreatedProposalIds[0];
        Assert.Equal("PASS", (await h.Send(new GetPoiProposalQuery(proposalId))).Revision.NavigationStatus);

        await AssertRenameKeepsPass(h, proposalId);
    }

    private static async Task AssertRenameKeepsPass(Harness h, Guid proposalId)
    {
        var stored = await h.Send(new GetPoiProposalQuery(proposalId));
        Assert.Equal("PASS", stored.Revision.NavigationStatus);
        var r = stored.Revision;
        var renamed = await h.Send(new CreatePoiRevisionCommand(h.StaffId, proposalId, new(Guid.NewGuid(), stored.CurrentRevision, stored.RowVersion,
            new(h.MapId, "B", r.Purpose, r.Description, r.X, r.Y, r.Yaw, r.CameraPreset))));

        Assert.True(r.NavigationFingerprint == renamed.Revision.NavigationFingerprint,
            $"Stored x={r.X} y={r.Y} yaw={r.Yaw} camera={r.CameraPreset}: fingerprint changed on a rename.");
        var after = await h.Send(new GetPoiProposalQuery(proposalId));
        Assert.Equal("B", after.Revision.Name);
        Assert.Equal("PASS", after.Revision.NavigationStatus);
        Assert.False(after.Revision.IsSubmitted);
    }

    private static decimal Number(string value) => decimal.Parse(value, CultureInfo.InvariantCulture);

    private static void AssertClearanceFailure(ValidationException error)
    {
        var failure = Assert.Single(error.Errors);
        Assert.Equal(MapPoiErrorCodes.PoseClearanceInsufficient, failure.ErrorCode);
        Assert.Equal(ClearanceMessage, failure.ErrorMessage);
    }

    private static PoiImportUpload File(string fileName, string id, string name = "POI nhập", string mapYaml = "map.yaml", string frame = "map",
        decimal x = 1.5m, decimal y = 1.5m, string? quaternion = null, bool verified = true) =>
        new(fileName, Encoding.UTF8.GetBytes(
            $"# recorded on the robot\nid: {id}\nname: {name}\nmap_yaml: {mapYaml}\nframe_id: {frame}\n" +
            // Invariant: a comma decimal separator (e.g. vi-VN) would turn "x: 1,5" into a second YAML key.
            string.Create(CultureInfo.InvariantCulture,
                $"pose: {{ x: {x}, y: {y}, yaw: 0.0{(quaternion is null ? "" : $", quaternion: {quaternion}")} }}\nverified: {(verified ? "true" : "false")}\n")));

    private static byte[] MapPackage(string? marker = null)
    {
        // A 4x4 metre map: the bottom-left cell is occupied, the rest are free.
        var pgm = "P2\n4 4\n255\n254 254 254 254\n254 254 254 254\n254 254 254 254\n0 254 254 254\n";
        var yaml = $"{(marker is null ? "" : $"# {marker}\n")}image: map.pgm\nmode: trinary\nresolution: 1\norigin: [0, 0, 0]\nnegate: 0\noccupied_thresh: 0.65\nfree_thresh: 0.196\n";
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, text) in new[] { ("map.yaml", yaml), ("map.pgm", pgm) })
            {
                // A ZIP entry records its write time, which would give each rebuild of this package a new SHA-256.
                var entry = archive.CreateEntry(name);
                entry.LastWriteTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
                using var output = entry.Open();
                output.Write(Encoding.ASCII.GetBytes(text));
            }
        return stream.ToArray();
    }

    private static byte[] Marked(string marker) => MapPackage(marker);

    private sealed class Harness(InitialAdminSeederTests.EmptySchemaDatabase database, ServiceProvider provider, Guid technicalId, Guid staffId, Guid reviewerId, MapVersionView map)
        : IAsyncDisposable
    {
        public const string Note = "Ghi tại hiện trường.";
        public InitialAdminSeederTests.EmptySchemaDatabase Database => database;
        public Guid TechnicalId => technicalId;
        public Guid StaffId => staffId;
        public Guid ReviewerId => reviewerId;
        public Guid MapId => map.Id;
        public ApplicationDbContext Context() => new(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlServer(database.ConnectionString).Options);

        public static async Task<Harness> Create(bool deployed = true, decimal? clearanceMeters = null)
        {
            var database = await InitialAdminSeederTests.EmptySchemaDatabase.CreateAsync();
            var technical = await database.InsertUserAsync(true, username: "import.technical", roles: ["TECHNICAL_STAFF"]);
            var staff = await database.InsertUserAsync(true, username: "import.staff", roles: ["STAFF"]);
            var reviewer = await database.InsertUserAsync(true, username: "import.reviewer", roles: ["STAFF"]);
            var provider = BuildProvider(database, clearanceMeters);

            MapVersionView map;
            await using (var scope = provider.CreateAsyncScope())
                map = await scope.ServiceProvider.GetRequiredService<ISender>().Send(
                    new CreateMapVersionCommand(technical.Id, new("pilot", "Pilot", Guid.NewGuid(), MapPackage())));
            var harness = new Harness(database, provider, technical.Id, staff.Id, reviewer.Id, map);
            await harness.AddRobot(Robot);
            await harness.AddRobot("amr_backup");
            if (deployed) await harness.RecordDeployment(passed: true);
            return harness;
        }

        private static ServiceProvider BuildProvider(InitialAdminSeederTests.EmptySchemaDatabase database, decimal? clearanceMeters)
        {
            var settings = InvitationPrimitiveTests.ConfigurationValues().ToDictionary(pair => pair.Key, pair => (string?)pair.Value);
            settings["ConnectionStrings:DefaultConnection"] = database.ConnectionString;
            settings["Authentication:Jwt:SigningKey"] = InitialAdminSeederTests.TestJwtSigningKey;
            // Saving a route checks its dwell against the longest shift (docs/lich-tour-theo-ca.md §4).
            settings["Tours:Shifts:0:Code"] = "S1"; settings["Tours:Shifts:0:Name"] = "Ca sáng";
            settings["Tours:Shifts:0:Start"] = "08:00"; settings["Tours:Shifts:0:End"] = "10:00";
            if (clearanceMeters is { } clearance) settings["Maps:PoiClearanceMeters"] = clearance.ToString(CultureInfo.InvariantCulture);
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddApplication();
            services.AddSingleton<IConfiguration>(configuration);
            services.AddInfrastructure(configuration);
            // ADR-0066: a deployment PASS reads live Fleet Sync data against this freshness (the Api registers it in production).
            services.AddSingleton(new FleetSyncSettings(TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(5)));
            return services.BuildServiceProvider();
        }

        /// <summary>Stands in for the clearance rule arriving after these rows were written.</summary>
        public void UseClearance(decimal clearanceMeters) => provider = BuildProvider(database, clearanceMeters);

        public Task<MapVersionView> UploadMap(string area, string areaName, byte[] package, Guid requestId) =>
            Send(new CreateMapVersionCommand(technicalId, new(area, areaName, requestId, package)));

        public async Task<PoiProposalView> ReviseCamera(Guid proposalId, string camera)
        {
            var current = await Send(new GetPoiProposalQuery(proposalId));
            var revision = current.Revision;
            return await Send(new CreatePoiRevisionCommand(staffId, proposalId, new(Guid.NewGuid(), current.CurrentRevision, current.RowVersion,
                new(MapId, revision.Name, revision.Purpose, null, revision.X, revision.Y, revision.Yaw, camera))));
        }

        public async Task<Guid> ContentPoi(string sourceId)
        {
            var proposalId = (await Import([File($"{sourceId}.yaml", sourceId)])).CreatedProposalIds[0];
            return (await AddStaffContent(proposalId, "Thư viện", "Đây là thư viện.")).Revision.Id;
        }

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request)
        {
            await using var scope = provider.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<ISender>().Send(request);
        }

        public Task<PoiImportPreview> Preview(params PoiImportUpload[] files) =>
            Send(new PreviewPoiImportQuery(new(MapId, Robot, files)));

        public Task<PoiImportResult> Import(IReadOnlyList<PoiImportUpload> files, Guid? requestId = null) =>
            Send(new ImportPoiFilesCommand(technicalId, new(requestId ?? Guid.NewGuid(), MapId, Robot, Note, files)));

        // ADR-0066: a check needs the robot to hold the map, and a PASS needs a report on it since.
        public async Task RecordDeployment(bool passed, string robot = Robot)
        {
            await RobotReadinessTestSupport.AssignAndReportAsync(provider, database.ConnectionString, robot, MapId, technicalId);
            await Send(new RecordMapDeploymentCommand(technicalId, MapId, new(Guid.NewGuid(), robot, map.PackageSha256, passed, true, "Kiểm tra triển khai.")));
        }

        /// <summary>
        /// Staff names the imported POI (a content-only POI revision when the name changes) and its narration is
        /// approved by a second Staff (ADR-0060), as a route requires.
        /// </summary>
        public async Task<PoiProposalView> AddStaffContent(Guid proposalId, string name, string narration)
        {
            var current = await Send(new GetPoiProposalQuery(proposalId));
            var revision = current.Revision;
            if (revision.Name != name || revision.Purpose != StaffPurpose)
                await Send(new CreatePoiRevisionCommand(staffId, proposalId, new(Guid.NewGuid(), current.CurrentRevision, current.RowVersion,
                    new(MapId, name, StaffPurpose, null, revision.X, revision.Y, revision.Yaw, revision.CameraPreset))));
            await ApproveNarration(proposalId, narration);
            return await Send(new GetPoiProposalQuery(proposalId));
        }

        private const string StaffPurpose = "Giới thiệu điểm tham quan";

        /// <summary>Edits the POI's current draft in place when it has one (a POI made with the form, ADR-0079).</summary>
        public async Task<PoiNarrationRevisionView> ApproveNarration(Guid proposalId, string narration)
        {
            var current = (await Send(new GetPoiProposalQuery(proposalId))).Narration?.Draft?.RowVersion;
            var draft = await Send(new SavePoiNarrationDraftCommand(staffId, proposalId, new(Guid.NewGuid(), current, narration, null)));
            return await Send(new ApprovePoiNarrationCommand(reviewerId, proposalId, draft.RevisionNumber, new(Guid.NewGuid(), draft.RowVersion)));
        }

        private Guid? secondStop;

        private readonly HashSet<(decimal X, decimal Y)> startPois = [];

        /// <summary>
        /// A route of the given POI then a second stop at (3.5, 1.5), since a route needs two stops (docs/lich-tour-theo-ca.md §2).
        /// ADR-0083: the start pose is first imported as a verified POI (no narration needed), unless <paramref name="startPoi"/> is false.
        /// </summary>
        public async Task<RouteRevisionView> SaveRoute(Guid poiRevisionId, decimal startX = 2.5m, decimal startY = 2.5m,
            decimal? endX = null, decimal? endY = null, Guid? routeId = null, int expectedRevision = 0, bool startPoi = true)
        {
            if (secondStop is null)
            {
                var proposalId = (await Import([File("second-stop.yaml", "POI_SECOND_STOP", x: 3.5m, y: 1.5m)])).CreatedProposalIds[0];
                secondStop = (await AddStaffContent(proposalId, "Phòng lab", "Đây là phòng lab.")).Revision.Id;
            }
            if (startPoi && startPois.Add((startX, startY)))
                await Import([File($"start-{startPois.Count}.yaml", $"POI_START_{startPois.Count}", name: "Bãi đỗ", x: startX, y: startY)]);
            return await Send(new SaveRouteRevisionCommand(staffId, routeId, new(Guid.NewGuid(), expectedRevision, "Tuyến nhập", null, MapId,
                startX, startY, 0m, endX is null ? "LAST_POI" : "POSE", endX, endY, endX is null ? null : 0m,
                [new(poiRevisionId, 30, [new("FRONT", 10)]), new(secondStop.Value, 30, [new("FRONT", 10)])])));
        }

        public async Task AssertNothingImported() => await AssertCounts(0, 0, 0);

        public async Task AssertCounts(int proposals, int revisions, int verifications)
        {
            await using var db = Context();
            Assert.Equal(proposals, await db.PoiProposals.CountAsync());
            Assert.Equal(revisions, await db.PoiProposalRevisions.CountAsync());
            Assert.Equal(verifications, await db.PoiVerificationRecords.CountAsync());
            if (proposals == 0)
            {
                Assert.Equal(0, await db.PoiImportReceipts.CountAsync());
                Assert.Equal(0, await db.AuditLogs.CountAsync(audit => audit.Action.StartsWith("POI_")));
            }
        }

        private async Task AddRobot(string code)
        {
            await using var db = Context();
            var now = DateTimeOffset.UtcNow;
            db.Robots.Add(new Robot { Id = Guid.NewGuid(), RobotCode = code, SourceType = "PHYSICAL", IsDispatchEnabled = false, CreatedAt = now,
                FirstAcceptedSyncAt = now, FirstAcceptedMapKey = "pilot", FirstAcceptedFrameId = "map", CredentialHash = new byte[32] });
            await db.SaveChangesAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await provider.DisposeAsync();
            await database.DisposeAsync();
        }
    }
}
