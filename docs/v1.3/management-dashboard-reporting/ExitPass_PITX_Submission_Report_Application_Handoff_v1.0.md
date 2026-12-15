# ExitPass v1.3 PITX Submission Report application handoff

Status: source candidate; not deployed or runtime-qualified.

This document records the owner-authorized ExitPass v1.3 feature extension for the PITX Submission Report. It does not invent a BRD or SDD section reference. Older reporting artifacts remain historical context only.

## Application scope

- Central PMS exposes Management Platform list and detail reads only after current-session, epoch, credential, active-user, permission, role, and scope checks.
- `SYSTEM_ADMINISTRATOR` uses its existing `GLOBAL` assignment.
- `OPERATIONS_SUPERVISOR` is limited to its existing assigned `SITE` scopes.
- The dedicated permission is `pitx-submission-report.view`; no other role receives it.
- Out-of-scope Site and detail requests are concealed. Authorized reads, denials, source failures, and invalid responses are audited.
- The Management Platform route is `/management-platform/reports/pitx-submissions` and contains no acquisition, submission, observation, retry, or control action.
- Totals are disjoint by primary state. Receipt and ledger-finality counts are separate overlapping facts.
- The browser receives only bounded typed report facts; it does not receive the middleware key, store path, population claim, raw provider payload, or customer identity evidence.

## Middleware contract dependency

The application targets the reviewed in-process PITX report contract:

- `POST /v1/operations/submission-report/query`
- camel-case `SubmissionReportRequestV1` and `SubmissionReportResultV1`
- exact configured service identity plus a dedicated report-read key
- a single snapshot cutoff per request
- exact `deliveryId` for detail and bounded typed evidence
- typed `SubmittedValues` retained separately from source payable, including exact decimal amount, currency, minor-unit scale, minor units, mapping version, and nullable source-total identity
- `Available`, `Unavailable`, `Forbidden`, `InvalidRequest`, and `NotFound` availability outcomes

The reusable and PITX contract changes must be accepted before application integration is treated as releasable. The application must not replace the contract with SQLite access, a stopped-host CLI, or a second state machine.

The Central PMS client applies one effective deadline across response headers, bounded body reading, and deserialization. Caller cancellation remains caller cancellation; expiration of the client-owned deadline maps to the existing unavailable result. The body-cancellation regression waits until body reading has actually started before cancelling.

## Canonical database forward-migration handoff

Application-side catalog and test fixtures are not an installed-database migration. Database PR #45 provides a reviewable, unmerged idempotent forward migration that:

1. creates or reactivates `pitx-submission-report.view` without changing existing permission identities;
2. binds it to exactly `SYSTEM_ADMINISTRATOR` and `OPERATIONS_SUPERVISOR`;
3. preserves all current user-role assignments and scope grants;
4. updates `objects/reference-data/identity.v13-management-platform-role-permission-bundles.sql` and its generated build artifacts;
5. proves the accepted canonical database profile changes from 42 to 43 active permissions for `SYSTEM_ADMINISTRATOR` and from 20 to 21 for `OPERATIONS_SUPERVISOR`;
6. separately proves that an accepted application-reconciled installation retaining ten existing Operations Supervisor bindings changes from 30 to 31 without granting those ten through the production migration; and
7. proves that `SYSTEM_ADMINISTRATOR` remains `GLOBAL`, `OPERATIONS_SUPERVISOR` remains `SITE`, an unrelated `SITE_OPERATOR` assignment remains unchanged, unauthorized roles have no report binding, and repeated execution makes no duplicate binding.

The ten retained application-only bindings are `apt.access`; `cash-custody-movements.acknowledge`, `.correct`, and `.read`; and the six `fiscal-reporting` EJ, X, and Z read/generate/export permissions. They exist only in the disposable retained-profile fixture for this validation. No live database change is part of this application candidate.

## HTTPS transport deployment gap

The current Dev ingress is TCP stream pass-through and has no TLS termination or Windows-host route for the PITX report reader. The selected transport is therefore direct Kestrel HTTPS inside the existing PITX middleware host, not a new proxy, sidecar, or service.

Source qualification covers the existing-host TLS implementation. Deployment still requires a production OS certificate selected from `LocalMachine\\My`, a Docker-reachable private host binding, a certificate SAN matching the configured Central PMS origin, normal Central PMS trust validation, and private-key access scoped to the existing middleware worker identity. The deployed listener and firewall rule must be limited to the reviewed report endpoint and intended private network path.

The deployment must not invent a public hostname, reuse or broaden the POS private-key ACL, enable redirects/proxy/cookies, expose the dedicated key to the browser, or weaken normal certificate and hostname validation.

## Source validation recorded for this candidate

- Owner-reported pre-fix transcript chunk `918309` recorded 20 total cases: 16 passed and 4 failed. No standalone TRX, source manifest, clean commit identity, or exact dirty-tree identity was retained with that transcript, so this handoff does not assign it a tested SHA. The transcript-only failures were: API and source `SubmittedValues` remained null; a response body stalled after headers for about two seconds without returning `HOST_UNAVAILABLE`; and caller cancellation completed in about 2.019 seconds instead of under one second. The coordinator retains this as owner-reported transcript evidence only; it was not reproduced again.
- A later backend campaign was reported as running separately from this retained evidence. At the read-only checkpoint, no active local `dotnet` process or newly written local result artifact established that run's source or result. It is not included in, and must not replace or be conflated with, the completed `88de3249…` qualification below.
- Central PMS source candidate tested and published: `88de324981d4ab1eb911f830ec76a726a4eac4eb`, tree `d80e7c41a3e3e579a9847c6a043421f56c043c54`, Windows x64, .NET SDK 8.0.421, `net8.0`.
- The retained UnitTests, Infrastructure, Application, Contracts, and Api binaries retain their actual embedded ProductVersion `1.0.0+dd5ac98b3b03ceaa30e53faadfdedf07573a135e`; they must not be described as binaries stamped `88de3249…`. Read-only paired DLL/PDB inspection matched all 801 tracked C# sources against the exact clean `88de3249…` source tree: UnitTests 175/175, Infrastructure 137/137, Application 334/334, Contracts 59/59, and Api 96/96, with matching DLL/PDB identifiers and zero unmatched sources. The only `dd5ac98…` to `88de3249…` source delta is the four-line test-only metrics-listener isolation.
- Focused Central PMS metrics/report/API transport regressions: 24 passed, 0 failed. They include the unchanged exact metrics assertions, actual Management API JSON serialization of `SubmittedValues`, separate source-payable mapping, a body stall after headers under the single deadline, and caller cancellation only after body reading starts.
- Central PMS complete unit suite: 2,667 passed, 22 failed, 0 not executed. Both metrics tests and all report-focused cases pass in the full result. The final 22 failure identities exactly match the preserved coordinator/root 22-failure run. The separate owner run containing the late 23rd metrics failure remains preserved.
- The late 23rd failure was test interference: `MetricCapture` listened by shared `Meter.Name` while parallel classes emitted the same counter. The correction binds only `CentralPmsMetricsTests` to the existing xUnit nonparallel collection pattern. `Assert.Single`, exact values and tags, timeouts, production metrics, and all other test concurrency remain unchanged.
- Retained backend evidence:
  - focused TRX: `D:/SourceCodes/ExitPass/worktrees/management-pitx-submission-report/TestResults/pitx-report-metrics-isolation-20261215/focused/focused.trx`, SHA-256 `8F467BE4036F63BC9CC6C1964C5CC7EF78B40098BDDBE134BA3C6BEECCF2BFE9`;
  - focused log: `D:/SourceCodes/ExitPass/worktrees/management-pitx-submission-report/TestResults/pitx-report-metrics-isolation-20261215/focused/focused.log`, SHA-256 `1B5B0EC3CA4C7AE443A24EA001242155C759E3D16961BA2B6334B6C24BE88CAA`;
  - full TRX: `D:/SourceCodes/ExitPass/worktrees/management-pitx-submission-report/TestResults/pitx-report-metrics-isolation-20261215/full/full.trx`, SHA-256 `B5C8A976659071B8D26F359D803DD8C143B1DAE5B8FDF1B7A12313499DF715D3`;
  - full log: `D:/SourceCodes/ExitPass/worktrees/management-pitx-submission-report/TestResults/pitx-report-metrics-isolation-20261215/full/full.log`, SHA-256 `D846942860D146E2A66A77FA447315B4FBD128DCB558A3B63A54FAFE7EECC26E`;
  - compiled-source correspondence: `D:/SourceCodes/PitxRead/.artifacts/pitx-report-corrections-20261215/metrics-compiled-source-correspondence.json`, SHA-256 `75FEABE9F371C75D8E770AD2E36C5503881C8374E4207142C2065B7F6BECBD2D`.
- The retained 22 failures are:
  - one PayMongo diagnostic source assertion finds the existing `HttpMethod.Get` status-query path;
  - three statutory-review assertions find retained plate fields or the approval-metadata classification where older expectations require a different boundary;
  - eleven controlled UAT void-smoke assertions receive the existing fail-closed rejection/HTTP 400 before their expected POS outcome;
  - one Operator Console source assertion does not find the expected HR identity-mapping table reference; and
  - six fiscal mapping assertions receive the retained `01:24:00` duration where the fixtures expect `1 hour 24 minutes`.
  These baseline failures remain an explicit qualification and are not represented as resolved by this feature.
- Management Platform candidate tested and published: `6d20f05c34d23187909d523506eb5b9dba737ef8`.
- Management Platform CI run `49452344845`: 456 unit tests passed, 99 browser tests passed, TypeScript typecheck passed, and the production build passed.
- Database candidate tested and published: `82372e06af1fcc282e4728b37cd4e33231b7f65f`, tree `1767370114b9b66c859c3f9f1fe832ccd4d42663`.
- Disposable PostgreSQL 16.14 validation passed for both first application and replay:
  - canonical database profile: `SYSTEM_ADMINISTRATOR 42→43`, `OPERATIONS_SUPERVISOR 20→21`;
  - accepted application retained profile: `SYSTEM_ADMINISTRATOR 42→43`, `OPERATIONS_SUPERVISOR 30→31`.
- Both database profiles retained populated SYSADMIN/GLOBAL, OPS/SITE, and unrelated SITE_OPERATOR/SITE assignments plus full-row digests for users, assignments, scopes, unrelated permissions, and unrelated role-permission rows.
- Retained database evidence:
  - canonical replay: `D:/SourceCodes/ExitPass/worktrees/db-pitx-submission-report-permission/TestResults/pitx-report-corrections-20261215/db-final-82372e06/canonical-07-after-replay.log`, SHA-256 `1505A6941632D05529DF05EE855C50D419B2DBF8E438EC56FA42775E8AA7BD81`;
  - retained-profile replay: `D:/SourceCodes/ExitPass/worktrees/db-pitx-submission-report-permission/TestResults/pitx-report-corrections-20261215/db-final-82372e06/retained_application-07-after-replay.log`, SHA-256 `34AAFD1F33133F2868426413018E3EFB32A6D343639B56DDE24576BE0D746BB8`;
  - focused static validator: `D:/SourceCodes/ExitPass/worktrees/db-pitx-submission-report-permission/TestResults/pitx-report-corrections-20261215/db-final-82372e06/01-focused-source-validator.log`, SHA-256 `9B943E51904AAFFFAEE7206FE7B44154EE24403D63713D54CF7B8F58B47221F4`;
  - historical catalog validator: `D:/SourceCodes/ExitPass/worktrees/db-pitx-submission-report-permission/TestResults/pitx-report-corrections-20261215/db-final-82372e06/02-approved-role-catalog-validator.log`, SHA-256 `400CB70FA739DB6276D5E465B3020C6D6E1FF97D7158F3DCD18290552EA14ED3`.
- Database PR #45 GitHub checks `db-object-source-validation` and `db-object-source-postgres-apply` both passed at the published head.
- Whitespace checks passed. Independent application and database reviews found no P1/P2 or correctness issue in the final corrections.

## Remaining acceptance gates

- accept the reusable and PITX report-contract source lineage;
- merge the validated canonical database forward migration in PR #45;
- approve and configure the HTTPS host route and protected report key;
- exercise authenticated API access with both authorized roles, an unauthorized role, out-of-scope Site and direct-detail denial, and stale-session rejection;
- verify the deployed browser workflow with real persisted role/scope assignments;
- confirm that middleware acquisition remains healthy and outbound submission remains disabled during read-only qualification.

Until those gates pass, this is a source candidate rather than a deployed or operationally accepted report.
