# Campus rewards

School rewards reuse the COLOR, SHAPE, FRAME and BUNDLE cosmetic definitions and student inventory used by club gifts. They are free conditional awards: no student claim or redeem route exists.

CTSV manages `/api/campus-rewards` for its canonical campus; system admins can manage all campuses. Draft rules bind to an existing semester and a school activity or verified quest in the same scope. Publishing locks the definition and condition; retiring stops future grants. Image uploads use the staff-only `campus-reward` media kind and verified storage attachment flow.

Supported conditions:
- `ACTIVITY_ATTENDANCE`: ActivityService confirms verified attendance, excluding cancelled sessions and draft/cancelled activities. Registration alone does not qualify.
- `QUEST_COMPLETED`: a completion receipt for the participant's criteria version exists, and the current approved policy, contribution ledger and live source status still satisfy the frozen quest criteria.
- `CONTEST_RANK`: the activity has Contest enabled, is completed and has a finalized result snapshot. Every tied student inside the inclusive rank range qualifies.

A hosted worker checks published rules each minute. Missing authorities fail closed and retry. Before granting, it checks the recipient's active canonical account and campus. A serializable transaction enforces stock and one grant per student/reward, creates a zero-cost receipt and adds missing cosmetics to the existing inventory. Grants and their evidence are append-only. Existing club contest grant routes exclude campus reward records so they cannot bypass school rules.

Stock counts student awards, including an award whose bundle components are already owned. When limited stock cannot cover all qualifiers, students are processed in ascending user ID; unused qualifiers retry until the reward is retired. This limit is explicit in the UI; no new XP or club wallet debit is generated.

UI: Admin `#/ctsv/activities?view=rewards`, CTSV ClubHub `/ctsv/rewards`, student ClubHub `/rewards`. Quests remain a separate feature. The catalog displays conditions and ownership, with no self-service reward action.
