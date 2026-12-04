# ADR-0083: The start of a route is a POI that Technical Staff verified

Date: 2026-12-04
Status: proposed at the owner's request (04/12/2026); backend and web implemented, no schema change; needs the owner's acceptance
Related: ADR-0021 (versioned map/POI and Technical verification), ADR-0040 (pose clearance), ADR-0060 (narration approved
by a second Staff), ADR-0061 (a stop names one exact POI revision), ADR-0062 (POI retirement), ADR-0065 (viewer vote, the
end is the last stop or the start)

## Context

Until now a route's start was a free pose: Staff clicked a point on the map, or copied a POI's pose as a shortcut, and
the form said "Không bắt buộc trùng một POI". Every stop of a route must be a POI with a Technical PASS, but the start,
where the robot waits before the Tour and where a voting route returns to, was never checked on the robot by Technical
Staff. A route test run drives from it, yet nothing recorded that the robot can stand there, localize and face the given
heading. On 04/12/2026 the owner asked that the start also be a POI that Technical Staff checked before the route is
approved.

## Decision

### 1. The start is a verified POI on the route's map

- A new route save (`POST /api/staff/routes`, `POST /api/staff/routes/{id}/revisions`) is accepted only when the start
  pose (`startX`, `startY`, `startYaw`) is exactly the pose of a POI revision on the selected map version whose newest
  result for its navigation fingerprint is PASS (verified on that map), and whose POI is neither discarded nor retired.
  Otherwise 409 `ROUTE_START_POI_NOT_VERIFIED`, "Điểm bắt đầu phải là một POI đã được Kỹ thuật kiểm đạt trên bản đồ
  này. Chọn điểm bắt đầu trong danh sách POI đã đạt kiểm chứng."
- The start POI may not be one of the route's stops (same POI, any revision): 409 `ROUTE_START_POI_IS_STOP`, naming
  the POI. The existing minimum distance between the start and every stop (`ROUTE_STOP_TOO_CLOSE`) still applies.
- The start POI needs **no** approved narration: the robot does not present there.
- The check runs after the stop checks (duplicate POI, stop evidence) and before narration, "unchanged" and distance
  checks, so Staff sees the start problem first when the stops are fine.

### 2. Submit and every recorded test run check it again

`POST .../revisions/{id}/submit` and the Technical test-run endpoint look the start POI up again and return 409
`ROUTE_START_POI_NOT_VERIFIED` when the start pose is not, or no longer, a verified usable POI (a newer FAIL, a discard or
a retirement since the save). So a route is never approved on a start Technical has not passed. A route revision saved
before this decision with a free start pose cannot be submitted or tested any more; Staff saves a new revision with a
POI start. Revisions that already have a PASS and the Tours on them are not touched: READY and Start do not check the
start POI.

### 3. No schema change

The revision keeps the start as a pose, as before. The start POI is found by its exact pose on the revision's map
(`IRouteRevisionRepository.FindPoiEvidenceAtPoseAsync`); POI poses are captured or placed, so two passed POIs at one exact
pose do not occur in practice, and if they did any one of them proves the start. The route's navigation fingerprint and
the shared-result path are unchanged (they already contain the start pose). The start POI's proposal row is not locked
by the save, unlike the stops' (ADR-0062: that lock must come before the map lock); a discard or retirement racing the
save is caught by the submit and test-run checks.

### 4. Views and the web

- `RouteRevisionView` gains `startPoiRevisionId` and `startPoiName`, null when the start pose is not a verified POI.
- The route form's step 3 ("Điểm bắt đầu và kết thúc") picks the start from the map's passed POIs that are not stops
  ("POI làm điểm bắt đầu"); the map only shows the chosen POI, a free position can no longer be placed. A kept start the
  server reports as no POI shows a warning and blocks Next until a POI is chosen. The review step names the POI.
- The route page warns and disables "Gửi chạy thử" for the current revision when `startPoiRevisionId` is null and the
  revision has no PASS.

## Consequences

- Before a route can be approved Technical Staff checks the start on the robot like any other POI (position, heading,
  localization), so the parking spot becomes a POI ("Bãi đỗ") in the POI list. It needs no narration and is never offered
  as a stop unless Staff writes and approves one.
- Existing routes that are not PASS yet need a new save with a POI start; PASS routes keep running.
- `robot/tools/route_test` already reads the start from a POI file; no robot change.
- Tests: `RouteStartPoiTests` (unit) and the SQL/HTTP fixtures now create a verified start POI.
