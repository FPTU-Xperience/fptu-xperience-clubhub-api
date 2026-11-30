# Product workflow baseline — 30 November 2026

This is a source/automation baseline for the API, ClubHub and Admin batch. It is
not production-account acceptance. The four business actors are Student, Club
BOD, Student Affairs/CTSV and System Admin. The API is a technical layer. Mobile
is a peer client in the specification; its implementation source is absent from
this workspace and no device acceptance is claimed.

| Area | Business flows represented in the current sources |
| --- | --- |
| Identity and account | Google/configured email authentication; staff SSO between UIs; session refresh/logout/revocation; account locking; school accounts and canonical platform roles; own profile/privacy/media. |
| Academic context | Semester configuration, active roster lookup, preview/commit student imports and carry-forward; approved versioned experience policies and benchmark/radar thresholds. |
| Club creation | Student formation application, corrections/resubmission, campus-scoped review and actual club/owner creation after approval. |
| Club membership | Join application and BOD decision; roster-eligible invitation and explicit student consent; withdrawal/removal, membership history and scoped member views. |
| Club governance | Owner, current Vice and Secretary authority; specialist groups, duties and delegations; financial-duty restrictions; semester revisions/reports; independent ownership transfer and disband requests. |
| Semester continuity | Two committed consecutive rosters; preview and versioned commit; two-absence termination; eligible Vice succession; PAUSED state; independent emergency nomination, cancellation, recipient consent/decline and reactivation. |
| Discovery | Campus/internal activity visibility, club/activity tags and filters, actual recommendation integration and explicit source availability. Public activities remain same-campus; internal participation follows participating-club membership. |
| Activity opening | Club dossier, objectives/schedule/venues, planned work and staffing/recruitment; campus-created activities and handover; independent review, policy source and raw funding reservation; publication and registration windows. |
| Activity participation | Registration/cancellation and capacity; assignments/recruitment decisions; work completion/evidence; rotating QR/manual attendance, session versions and configured attendance windows. Attendance alone creates candidates, not funded XP. |
| Venue and equipment | Room/equipment catalog and maps; real booking requests, review, conflict/availability handling and cancellation/release. |
| Activity changes | Scheduled publication changes; explicit unknown-date postponement; campus-authorized resumption; cancellation and Not Held effects; real participant notifications and preserved history. |
| Activity closing | Final role confirmation; summary/evidence and deadline checks; independent review; return with reason, versioned corrections/resubmission and immutable history; only valid final approval releases eligible XP candidates. |
| Raw funding | Semester club/campus grants, reconciled balance/ledger, Gate-1 reservation, source recovery, complete-set Gate-2 review, explicit budget increase, unused release, cancellation/reversal/refund and duplicate/concurrency protection. Raw points are distinct from student XP balances and historical cash records. |
| Self-declared experience | Owned private evidence; canonical semester/attributes; direct CTSV submission or current-club referral, BOD review/corrections and forwarding; independent campus decision; linked ledger/reversal. Pending direct legacy records can upgrade under the same ID; historical decisions remain read-only. |
| Recognition and portfolio | Signed experience ledger and allocations; semester radar/index and titles/quests; certificates and certificate display/badge/frame persistence; own contribution/report history. New W policy versions preserve legacy M snapshots. |
| Resources and reporting | Protected activity documents/photos/video links; actual upload/download/detach; report attachments and export; club semester plans/reports and review; notifications and audit history. |
| Platform operations | Real account/role/configuration and health/audit views; service readiness, migrations and backup verification; production deployment excludes profiled/demo tools. |

The canonical owning modules are the service endpoint folders, their transactional
handlers/models and the two UIs' navigation/pages. The relevant new contracts are:

- `activity-corrections-resources-postponement.md`
- `raw-funding-and-versioned-index.md`
- `legacy-declaration-consolidation.md`
- `semester-club-continuity.md`

## Debt/gap disposition in this batch

| Known item | Implemented behavior / remaining verification |
| --- | --- |
| Simulated resource upload / 501 path | Actual authenticated bytes and metadata, protected downloads, content checks and deletion history. Retired provisional intent route cannot report a simulated success. |
| Closing report cannot return/revise | Return reason, author corrections, source versions, original deadline eligibility and final independent approval. |
| Certificate display identity/stale writes | Non-generated account key migration preserving existing records; first insert and stale-save tests, retry/session guards in ClubHub. |
| Secretary/Host authority mismatch | Current Chair/Vice/Secretary operational leadership and Host eligibility; protected owner-only boundaries and expired-term checks retained. |
| Postponement gap | Explicit postponed state, booking release, execution blocking, review-authorized new dates and actual notifications. |
| Raw funding gap | Actual append-only raw ledger and full-set settlement linked transactionally to XP effects, refunds and recovery. UI shows source amounts/evidence rather than inventing awarded totals. |
| Legacy declaration split | Canonical-only new intake, explicit owned pending-record upgrade and read-only historical decisions; no unledgered new approvals. |
| W versus historical M | Policy-versioned linear W for new approvals, original M retained for old snapshots. No historical rescore. |
| Roster continuity gap | Versioned preview/commit, retained history, eligible succession/pause and consent-based reactivation, with asynchronous activity/refund acknowledgements. |
| Deployment can select demo tools / mixed consumers | Production service selection rejects profiled/demo tools. Old application consumers stop before new producers start; SQL/Redis and durable events remain intact. |

The complete batch still requires green final CI and coordinated release before
the deferred production-account acceptance. Browser fixtures, source checks and
SQLite/SQL tests must retain their evidence labels. They do not close acceptance
items for actual Hanoi/HCMC accounts, handover, badge placement or device behavior.

The review-2 policy file labels additional v1.7 engineering proposals as a
preparation/discussion baseline. Those proposals are not silently treated as
approved production calibration. Cash/banking/tax settlement remains outside SRS
OS-02. No Mobile client is fabricated to fill its missing source.
