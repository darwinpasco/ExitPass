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
- `Available`, `Unavailable`, `Forbidden`, `InvalidRequest`, and `NotFound` availability outcomes

The reusable and PITX contract changes must be accepted before application integration is treated as releasable. The application must not replace the contract with SQLite access, a stopped-host CLI, or a second state machine.

## Canonical database forward-migration handoff

The application-side catalog and test fixtures are not an installed-database migration. The canonical `exitpassdb_v1.2` owner must provide an idempotent forward migration that:

1. creates or reactivates `pitx-submission-report.view` without changing existing permission identities;
2. binds it to exactly `SYSTEM_ADMINISTRATOR` and `OPERATIONS_SUPERVISOR`;
3. preserves all current user-role assignments and scope grants;
4. updates `objects/reference-data/identity.v13-management-platform-role-permission-bundles.sql` and its generated build artifacts;
5. updates canonical validation expectations from 42 to 43 active permissions for `SYSTEM_ADMINISTRATOR` and from 30 to 31 for `OPERATIONS_SUPERVISOR`;
6. proves that `SYSTEM_ADMINISTRATOR` remains `GLOBAL`, `OPERATIONS_SUPERVISOR` remains `SITE`, unauthorized roles have no binding, and repeated execution makes no duplicate binding.

No live database change is part of this application candidate.

## HTTPS transport deployment gap

The current Dev ingress is TCP stream pass-through and has no TLS termination or Windows-host route for the PITX report reader. The selected transport is therefore direct Kestrel HTTPS inside the existing PITX middleware host, not a new proxy, sidecar, or service.

Source qualification covers the existing-host TLS implementation. Deployment still requires a production OS certificate selected from `LocalMachine\\My`, a Docker-reachable private host binding, a certificate SAN matching the configured Central PMS origin, normal Central PMS trust validation, and private-key access scoped to the existing middleware worker identity. The deployed listener and firewall rule must be limited to the reviewed report endpoint and intended private network path.

The deployment must not invent a public hostname, reuse or broaden the POS private-key ACL, enable redirects/proxy/cookies, expose the dedicated key to the browser, or weaken normal certificate and hostname validation.

## Source validation recorded for this candidate

- Central PMS focused report/RBAC regressions: 102 passed, 0 failed.
- Central PMS complete unit suite at the candidate: 2,661 passed and 22 failed. The unchanged accepted base `2e2f83cfa695a7e421388f4e60ef250d2cef5325` produced the same 22 named failures with 2,631 passed; the candidate therefore adds 30 passing tests and no new complete-suite failure.
  - one PayMongo diagnostic source assertion finds the existing `HttpMethod.Get` status-query path;
  - three statutory-review assertions find retained plate fields or the approval-metadata classification where older expectations require a different boundary;
  - eleven controlled UAT void-smoke assertions receive the existing fail-closed rejection/HTTP 400 before their expected POS outcome;
  - one Operator Console source assertion does not find the expected HR identity-mapping table reference; and
  - six fiscal mapping assertions receive the retained `01:24:00` duration where the fixtures expect `1 hour 24 minutes`.
  These baseline failures remain an explicit qualification and are not represented as resolved by this feature.
- Management Platform complete unit suite: 453 passed, 0 failed.
- Management Platform TypeScript typecheck: passed.
- Management Platform production build: passed, with the existing chunk-size warning.
- Whitespace checks: passed in both application worktrees.

## Remaining acceptance gates

- accept the reusable and PITX report-contract source lineage;
- merge and validate the canonical database forward migration;
- approve and configure the HTTPS host route and protected report key;
- exercise authenticated API access with both authorized roles, an unauthorized role, out-of-scope Site and direct-detail denial, and stale-session rejection;
- verify the deployed browser workflow with real persisted role/scope assignments;
- confirm that middleware acquisition remains healthy and outbound submission remains disabled during read-only qualification.

Until those gates pass, this is a source candidate rather than a deployed or operationally accepted report.
