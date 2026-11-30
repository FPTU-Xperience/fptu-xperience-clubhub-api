# Semester club continuity

CTSV previews and commits one club's transition using two committed campus rosters
for consecutive configured semesters. The target semester must be active. The
internal roster-proof read never initializes a roster or silently carries one
forward. A missing roster or unavailable authority blocks the operation.

Preview records the exact roster revisions/versions, club version, current
memberships, leadership and governance sources. It expires after one hour and
belongs to its reviewer. Commit rechecks live staff/campus authority and the
entire source fingerprint in a serializable transaction. A unique club/target
semester constraint prevents repeat transitions; a club cannot roll backward.
All writes use Idempotency-Key. A replay never recounts inactivity or ownership.

Only approved members absent from both active-student rosters end membership.
An absence in one semester retains membership. Departures preserve the original
membership, past contribution eligibility, immutable membership actions and old
governance snapshots. The target governance revision removes assignments that
are no longer current without rewriting the previous semester.

An eligible current owner remains owner. Otherwise one currently approved,
unexpired Vice appointment may succeed if its student remains eligible in the
target roster, owns no other club and holds no conflicting financial duty.
Multiple eligible Vice appointments require reconciliation; array order never
chooses a successor. Without an eligible Vice, the club becomes PAUSED and loses
active ownership/recruitment. Generic profile/manager assignment cannot bypass
the formal reactivation workflow.

## Emergency nomination and consent

For a paused club, live campus staff search the authoritative active roster and
nominate an eligible student with current club/roster versions and a reason. The
nomination records its exact pause transition. It grants no ownership before
acceptance. A candidate can decline; the club remains paused. Staff may cancel a
pending offer and nominate someone else. Only its recipient may accept, explicitly
agreeing to club rules and participation. Acceptance rechecks roster/account,
campus, ownership and financial-duty conditions, records membership consent and
activates exactly one owner. History and audit remain append-only.

Admin exposes preview, commit, history, eligible-candidate search and nomination
management in Club detail. ClubHub exposes private offers in My Clubs and scoped
rollover history under governance. BOD history contains club members only; it
does not expose the campus-wide roster used internally.

## Activity and funding effects

A durable pause event carries the committed transition ID. Activity verifies its
source proof, including any later accepted reactivation timestamp, before applying
effects. It cancels affected future/postponed club-owned activities, releases room
and equipment bookings, invalidates attendance windows and emits source
cancellation/refund events. Completed/finalized history and campus-owned handovers
remain intact. A delayed pause cannot cancel activities created after reactivation.
An inbox prevents duplicate effects. Staff can read an actual PENDING/APPLIED
processing acknowledgement; UI never assumes asynchronous completion.

Raw pools stay separated by original club/campus/semester. Campus staff retain
financial history/reconciliation access when a club becomes inactive; new grants,
reservations and increases are blocked. An abandoned unspent opening can refund
against proved inactivity. A refunded opening revision cannot replay its former
reservation receipt. Previously awarded effects require their linked reversal
before a dependent refund. Historical completed closing reports remain available
to current independent campus staff without restoring former BOD authority.

## Main routes

- `GET /api/clubs/{clubId}/rollovers?page=...`
- `POST /api/clubs/{clubId}/rollovers/preview`
- `POST /api/clubs/{clubId}/rollovers/{previewId}/commit`
- `GET /api/clubs/{clubId}/emergency-candidates?semesterId=...&search=...&page=...`
- `GET|POST /api/clubs/{clubId}/emergency-nominations`
- `POST /api/clubs/{clubId}/emergency-nominations/{id}/cancel`
- `POST /api/clubs/{clubId}/emergency-nominations/{id}/decision`
- `GET /api/clubs/emergency-nominations/me?page=...`
- `GET /api/activities/clubs/{clubId}/pause-effects/{transitionId}`

Local transactional integration tests and controlled browser fixtures are not
real-account acceptance. SQL migration/concurrency checks run in CI; production
acceptance is deferred until the combined implementation is ready.
