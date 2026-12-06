# `fleet_bridge`

ROS 2 Humble package for the Fleet Sync v1 HTTPS endpoint. It reads the latest
`map -> base_footprint` TF and reports execution status as `UNKNOWN`. HTTPS is
sent by a single background worker; callbacks do not perform network I/O. By
default it is telemetry-only: it creates no ActionClient and no publisher.

See [the deployment and test guide](../../../docs/fleet-bridge.md) before
running this package. Its launch file starts only this node and does not alter
the native Nav2, localization or DDS configuration. Its launch namespace
defaults to `robot_01`; confirm the namespace with read-only graph inspection
and override `robot_namespace` if the surveyed graph uses another name.

## Mini PC diagnostics report (on by default)

`diagnostics_enabled: true` adds a second background HTTPS thread that sends one snapshot every
`diagnostics_period_sec` (10 s, allowed 1..30 s) to `POST /api/fleet/v1/diagnostics`, with the same credential
and TLS rules as Fleet Sync. The URL is the sibling of `FLEET_SYNC_URL` unless `diagnostics_url` is set. The
backend shows it on the Technical Staff pages `/technical/dashboard` and `/technical/monitoring`, and treats a
report older than 60 s as stale. It is observation only: it never changes Fleet Sync, Nav2 or commands, and a
failed report is dropped (never retried) and logged once until a report is accepted again.

| Report section | Source |
|---|---|
| `miniPc.cpuPercent` | `/proc/stat` busy share since the previous report (null on the first) |
| `miniPc.memory` | `/proc/meminfo` `MemTotal` / `MemAvailable` |
| `miniPc.disk` | `statvfs(diagnostics_disk_path)` (default `/`), same basis as `df` |
| `miniPc.cpuTemperatureCelsius` | hottest `/sys/class/thermal` zone of type `x86_pkg_temp`, `coretemp`, ... |
| `miniPc.gpu` | null: not measured on the Mini PC |
| `sensors.lidar` / `odometry` / `depthCamera` | arrival rate of `scan`, `wheel/odom`, `camera/depth/points` (relative to the namespace), raw subscription with sensor-data QoS |
| `sensors.imu` | the `stm32_bridge` `<namespace>/stm32_bridge_node: imu` status on `/diagnostics` (level, message, outages, firmware counters) |
| `ros2` | `middlewareStatus: OK`, `tfValid` from this node's `map -> base_footprint` sample, `nav2State: UNKNOWN`, no node list |

Anything that cannot be measured is sent as null ("could not measure"), never zero. A sensor topic with no
message yet is `UNKNOWN`; silent for `diagnostics_stale_after_sec` (3 s) is `STALE`; below its minimum rate is
`WARN`. Set a topic parameter to `""` for a sensor the robot does not have (`NOT_EQUIPPED`). Nodes and Nav2 state
are not reported because graph introspection is unreliable under the Fast DDS Discovery Server. Set
`diagnostics_enabled: false` to turn the report off. Code: `diagnostics.py` (pure logic and HTTPS loop,
`test/test_diagnostics.py`) and `diagnostics_ros.py` (subscriptions only, no publisher).

## Nav2 planned path (on by default, ADR-0082)

`planned_path_enabled: true` subscribes to `planned_path_topic` (`plan`, Nav2 `planner_server`, depth 1) and the
latched goal status of `planned_path_nav_action` (`navigate_to_pose/_action/status`) in the namespace. While a goal
is ACCEPTED, EXECUTING or CANCELING, each Fleet Sync report carries the latest plan as `plannedPath`, thinned to points
at least `planned_path_min_spacing_m` (0.1) apart and at most `planned_path_max_points` (50, allowed 2..100). When the
goal ends the path is dropped; a plan in another frame than `map_frame` is ignored. It only reads: it sends or cancels
no goal and gates nothing. The Live Operations map draws it in place of the straight leg. Code: `planned_path.py`
(pure logic, `test/test_planned_path.py`) and `planned_path_ros.py` (subscriptions only).

A report may leave the path out while the backend holds it (`PlannedPathPacing`): the backend keeps the last path
while one stream stays NAVIGATING on one leg. A plan whose points all stay within `planned_path_change_m` (0.1) of the
last path sent, with the same goal end, is left out until `planned_path_resend_sec` (2.0) after that path was sent;
the resend renews `capturedAt` well inside the backend's 5 s path freshness. What the backend holds is learnt only from
acknowledged reports; a new stream or a skipped uncertain report sends the path again. `planned_path_resend_sec: 0`
sends it with every report, which a backend without the carry-over needs: deploy the backend first.

## Head receiver (off by default, ADR-0045)

`head_enabled: true` adds a Fleet Head v1 long-poll loop (`docs/contracts/fleet-head/v1/`): the Operator's head
buttons from the web reach the `stm32_bridge` head interface in the same namespace. With `false` (the default) nothing
polls and `bus_interfaces` is not imported. Independent of `commands_enabled`; the backend must also set
`FleetHead:Enabled=true`.

| Command | ROS |
|---|---|
| `STEP` | publish `head/step` |
| `JOG` | publish `head/jog` at 10 Hz until this robot's receipt time + `ttlMs`, then `0,0` once |
| `STOP` | release a jog, call `head/stop` |
| `ANGLE` | release a jog, send `head/set` (mode angle) without waiting; a goal stm32_bridge refuses (not referenced, limit) is logged |
| `SWEEP` | release a jog, call `head/sweep` (`HeadSweep`, `amplitude_deg` = `sweepDeg` or 0 for the default); stm32_bridge runs the whole left -> right -> back sweep |
| `HOME` | release a jog, send `head/set` (mode home): find the stops, back to 0/0 (Staff "Tự canh chỉnh đầu camera", also before Start) |

Each `seq` runs once, in order; a new backend `epoch` restarts the count. A failed ROS call is logged and the next
command still runs. The latest `head/state` (fresh within 2 s) rides on the next poll. `head_wait_ms` (1500) must stay
below `request_timeout_sec`. Code: `head.py` (pure logic, `test/test_head.py`), `head_worker.py` (HTTPS thread),
`head_ros.py` (the only module allowed publishers, and only `head/step`/`head/jog`).

**POI head (`head_poi_auto: true`, with `head_enabled`).** The robot turns the head at POIs by itself, from any Nav2
goal sender (RViz, bus_manager, Fleet Commands):

1. Every `head_poi_refresh_sec` (5 s) a background thread reads `GET /api/fleet/head/v1/pois`: the running Tour's
   stops, or the verified POIs on the robot's map, each with the camera preset Staff set, plus `autoMotion`.
   A failed refresh keeps the last good list.
2. `head_ros.subscribe_poi_head` listens to `<head_poi_nav_action>/_action/status` (default `navigate_to_pose`).
   The first, latched message is history and is ignored.
3. A goal that starts `EXECUTING` -> `head/set` 0/0 (front). A goal that `SUCCEEDED` with the latest TF pose
   `map -> base_footprint` within `head_poi_radius_m` (0.6 m) of a POI -> that POI's preset
   (`head/set` angle, or `head/sweep`); `NONE` does nothing. Nothing happens while `autoMotion` is false.
   The head turns exactly the preset angle from the robot's front (`FRONT` 0, `LEFT` +90, `RIGHT` -90,
   `ANGLE:pan,tilt`). The robot heading is never added: the ~17° Nav2 may leave between the robot and the POI yaw
   (`yaw_goal_tolerance` 0.30 rad) turns the camera with the robot (owner's choice 02/12/2026; the
   `head_poi_max_yaw_correction_deg` parameter and its code were removed 06/12/2026).
   The robot turns PAN at most ±160° (firmware `HEAD_PAN_LIMIT_CDEG`, 03/12/2026): a preset stored up to the
   backend's ±170 is held at ±160 and logged (`PAN held at 160`), never dropped.

Code: `poi_head.py` (pure logic, `test/test_poi_head.py`), `head_worker.PoiListWorker`.

**No hand control while driving (`head_block_while_driving: true`, with `head_enabled`; ADR-0045 addendum 5).**
The same goal-status subscription tells the receiver whether a Nav2 goal is active (ACCEPTED, EXECUTING or
CANCELING). While one is, a Staff `STEP`, `JOG`, `ANGLE`, `SWEEP` or `HOME` is logged and dropped, and the head is
released; `STOP` and a JOG release still go through. When a goal starts, a JOG still held is released at once. The
robot's own POI head moves are not affected. The backend refuses the same presses with `HEAD_ROBOT_MOVING`; this is
the robot's own check, for any goal sender (RViz, bus_manager, Fleet Commands). Works with `head_poi_auto: false`.

## Command receiver (off by default)

`commands_enabled: true` adds a Fleet Commands v1 poll loop
(`docs/contracts/fleet-commands/v1/`). With `false` (the default) nothing polls, no
Nav2 type is imported and telemetry is unchanged. **Do not enable it on a physical
robot:** the safety work below belongs to M2.3. Test with
[`robot/tools/fleet_commands_stub`](../../../tools/fleet_commands_stub/README.md) and Gazebo.

| Command | Bridge action | Result reported |
|---|---|---|
| GoTo, map or frame differs from the configured one | no goal | `REJECTED` `MAP_MISMATCH` |
| GoTo received after `acceptBy` by this clock | no goal | `REJECTED` `EXPIRED` |
| GoTo while another leg runs, or the result buffer is full | no goal, no preempt, no queue | `REJECTED` `BUSY` |
| GoTo with a `commandId` already seen | nothing | none |
| GoTo otherwise | Nav2 `NavigateToPose` | `ACCEPTED` when Nav2 accepts; `REJECTED` `NAV2_REJECTED`/`NAV2_UNAVAILABLE` otherwise |
| Nav2 `SUCCEEDED` | | `TERMINAL` `ARRIVED`, also after a Cancel: arrival beats cancel |
| Nav2 `ABORTED` | | `TERMINAL` `FAILED` `NAV2_ABORTED` |
| Nav2 `CANCELED` | | `TERMINAL` `CANCELLED` if the backend asked, else `FAILED` `NAV2_CANCELED` |
| Cancel for the running leg | cancels that goal | `ACCEPTED` on the Cancel |
| Cancel for another leg | nothing | `REJECTED` `UNKNOWN_LEG` |

Telemetry reports `IDLE`, or `NAVIGATING` with `legId` while a goal runs. Results are
kept in order, in memory, until the backend answers `200` or a definitive `4xx`; network
errors, `5xx`, `401` and `503` keep them. The buffer holds 32: past that an `ACCEPTED` may be
dropped with a log line, a `TERMINAL` never, and new GoTos are refused with `BUSY`.

Each round posts the kept results first and then always polls, even when a result post
failed, so a result the backend cannot take yet never keeps a Cancel from arriving. A GoTo
polled in that round still meets the rules above (`BUSY` while a leg runs or the buffer is
full). The round counts as healthy only when both the results and the poll succeeded;
otherwise the next round backs off.

**Operating rule:** while `commands_enabled` is true, do not run `route_test.py` or send
goals from RViz. One goal sender per robot (`docs/architecture.md` §3.5). `route_test.py`
refuses to run, and any other goal trips the checks below.

**Motion permit (ADR-0049).** With `commands_enabled`, the bridge publishes `motion_permit`
(`std_msgs/Bool`, RELIABLE, VOLATILE) every `motion_permit_period_sec` (0.2 s). It is `true`
only while the last HTTP 200 poll with a valid body is younger than
`motion_permit_link_timeout_sec` (1.5 s). If the link is lost during a leg, the bridge cancels
its own goal, holds the permit false until Nav2 ends that leg, and reports `FAILED`
`LOCAL_LINK_LOSS`, or `ARRIVED` if arrival came first. `mode_manager` must run with
`require_motion_permit: true`. A `BOOT` or `PERMIT_LOST` latch is cleared by the next leg the
backend sends: just before that goal the bridge calls `motion_inhibit_reset`, which `mode_manager`
still refuses while any goal is active, the permit is stale or the E-stop is on; a refusal rejects
the GoTo with `MOTION_GATE_LATCHED` (ADR-0049 addendum). Restoring the link alone never clears it.
An `ESTOP` latch still needs a person on the robot (`robot reset-latch`).
If Nav2's result cannot be read, no terminal result is sent and telemetry reports `UNKNOWN`.

**Readiness (ADR-0049).** With `commands_enabled` the bridge reports real `localized`,
`motionReady` and `faultCode`, and refuses a GoTo locally by the same rules. A source with no
data gives null. `report_period_sec` must be below 2.0 or the node refuses to start; the
fleet command profile uses 0.5. The telemetry-only path keeps reporting null.

`localized` needs an AMCL pose, a TF `map -> base_footprint` whose stamp advanced within 1 s,
and AMCL variance within `localized_max_xy_variance` (0.09) and `localized_max_yaw_variance`
(0.05). These limits are to be measured at GATE A: AMCL does not update while stationary, and
RViz's default initial pose has variances of 0.25 and 0.0685, so `localized` stays false until
the robot has moved a little.

The map check needs `map_package_path` (the exact uploaded ZIP) and `map_package_sha256`, copied
with `map_key` from the same MapVersion row and checked by a second person. It reads
`yaml_filename` from `map_server` and compares that yaml and its `image:` file with the ZIP.

**Goals this bridge did not send** give `FOREIGN_NAV_GOAL`, or `UNOWNED_GOAL_AT_STARTUP` if found
at startup: telemetry `UNKNOWN`, `motionReady` false, permit false. The bridge never cancels
them. `follow_path`, `spin` and the other actions `bt_navigator` sends itself count only when
no navigation goal is active for 1 s.

A restart starts a new stream and remembers nothing, so it never re-runs a command.
