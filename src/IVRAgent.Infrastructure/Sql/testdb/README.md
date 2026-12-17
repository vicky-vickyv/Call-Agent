# IVR_SampleDb: the test database and the test card

A small, invented stand-in for a real projects database. The call agent only **reads** it (`ConnectionStrings:Projects`). It has the same table and column
names for the 17 tables the flows read, so a flow written for one runs on the other; moving to the real database is a change of connection string. Everything in it is
invented: the owner ("Harlow"), the people, the projects, the equipment. Phone numbers are in the 555-01xx range, e-mail addresses end in `.example`.

## Build it (local SQL Server, from this folder)

| Order | Script | Run in | What it does |
|---|---|---|---|
| 1 | `00-create-database.sql` | master | creates `IVR_SampleDb` |
| 2 | `01-schema.sql` | IVR_SampleDb | the 17 tables, keys and indexes |
| 3 | `02-seed-reference-and-users.sql` | IVR_SampleDb | statuses, issue kinds, equipment and asset kinds, 6 user groups, 9 users with profiles |
| 4 | `03-seed-projects.sql` | IVR_SampleDb | 4 projects, their levels, which groups see them, 7 tests per project |
| 5 | `04-seed-equipment-assets.sql` | IVR_SampleDb | 104 pieces of equipment, 1,026 assets |
| 6 | `05-seed-tests-and-issues.sql` | IVR_SampleDb | 236 equipment tests, 492 asset tests, 15 issues |
| 7 | `06-test-callers.local.sql` | Call Agent | the test callers and their passcodes (git-ignored: it holds the passcodes) |

Every script can be run again. `90-reset-project-data.sql` empties the projects and what hangs on them so steps 4 to 6 can be rebuilt; the rows come back identical (no random
numbers). Then point `ConnectionStrings:Projects` (local settings) at `IVR_SampleDb`.

## The test card

A caller is recognised by the number they call from, then verified with their passcode (typed on the keypad after pressing 1, or said). The passcodes are in
`06-test-callers.local.sql`: give each tester only their own. On the dev phone choose **Call as** the persona below. A user sees the projects they administer plus those of their
user group; the archived project (Harlow Pine Bluff) is never told to anyone.

The projects: **Harlow Cedar Ridge** (Active, 48 equipment, 463 assets), **Harlow Cedar Point** (Active, 34, 330; the name sounds like Cedar Ridge on purpose),
**Harlow Oak Hollow** (On Hold, 18, 176), and the archived **Harlow Pine Bluff**.

### Daniel Whitaker (Owner admin)
- Dev phone: **Call as daniel** (number +1 225 555 0101). Administers Cedar Ridge and Cedar Point; also in the owner group, which holds Cedar Ridge (counted once).
- After verification: *You have 2 projects with 82 pieces of equipment and 793 assets.*
- Projects: Harlow Cedar Point (Active, 34 equipment, 330 assets); Harlow Cedar Ridge (Active, 48 equipment, 463 assets)
- Equipment, largest kinds: DATA HALL POWERBOX 43, MAINTENANCE POWERBOX 9, NETWORK POWERBOX 6 (13 kinds in all). How far it has come: Level 1 25, Level 2 24, no level yet 17, Level 3 16.
- Assets, largest kinds: Electrical Equipment 149, Electrical Fixtures 141, Data Devices 135. Tests: 574 tests: 384 signed, 190 not signed. Issues: 10; the newest: "Cooling coil fan runs backwards at start-up; rotation reversed" (Open, Harlow Cedar Point).

### Priya Raman (Electrical contractor)
- Dev phone: **Call as priya** (number +1 225 555 0102). Sees the three active projects through her group. (Marcus Odom is in the same group but is not a caller.)
- After verification: *You have 3 projects with 100 pieces of equipment and 969 assets.*
- Projects: Harlow Cedar Point (Active, 34 equipment, 330 assets); Harlow Cedar Ridge (Active, 48 equipment, 463 assets); Harlow Oak Hollow (On Hold, 18 equipment, 176 assets)
- Equipment, largest kinds: DATA HALL POWERBOX 53, MAINTENANCE POWERBOX 11, NETWORK POWERBOX 7 (13 kinds in all). How far it has come: Level 1 30, Level 2 30, Level 3 20, no level yet 20.
- Assets, largest kinds: Electrical Equipment 183, Electrical Fixtures 172, Data Devices 169. Tests: 706 tests: 473 signed, 233 not signed. Issues: 14; the newest: "Cooling coil fan runs backwards at start-up; rotation reversed" (Open, Harlow Cedar Point).

### Elena Marquez (Functional test)
- Dev phone: **Call as elena** (number +1 225 555 0103). Three active projects through her group. She also administers the archived Pine Bluff, which is never mentioned.
- Hears exactly what Priya hears (3 projects, 100 pieces of equipment, 969 assets, 14 issues).

### Jordan Wells (Project administrator)
- Dev phone: **Call as jordan** (number +1 225 555 0107). Administers Oak Hollow only, so "the project" is never ambiguous: the agent must not ask which one.
- After verification: *You have 1 project with 18 pieces of equipment and 176 assets.*
- Equipment, largest kinds: DATA HALL POWERBOX 10, MAINTENANCE POWERBOX 2, Automatic Transfer Switch 1 (8 kinds in all). How far it has come: Level 2 6, Level 1 5, Level 3 4, no level yet 3.
- Assets, largest kinds: Data Devices 34, Electrical Equipment 34, Electrical Fixtures 31. Tests: 132 tests: 89 signed, 43 not signed. Issues: 4; the newest: "General observation recorded during the walk-down: access to the east powerbox is blocked" (Open, Harlow Oak Hollow).

### Tyler Brooks (Construction dept)
- Dev phone: **Call as tyler** (number +1 225 555 0104). Verified, but has no project at all.
- After verification: *You're verified, Tyler. You have 0 projects with 0 pieces of equipment and 0 assets.* Nothing else is available.

### Callers that must NOT get in
- **Hannah Ostrowski** (**Call as hannah**, +1 225 555 0105): her number is on file but switched off, so she is treated as unknown: nothing is looked up.
- **Unknown number** (**Call as unknown**): not on file, so the agent says project details are only given to a registered number and offers to take a message. Gregory Patterson
  (mechanical contractor) is a user with no number on file; Marcus Odom and Rachel Nguyen are users who are not callers.
- **A wrong passcode** is refused without saying what was wrong; **three wrong ones** close the check for the rest of the call. Another user's passcode never works.

### Things worth trying
- Ask for equipment by tag: `HCR1-PB01.PBGPL.01` belongs to **two** panelboards of Cedar Ridge, so the agent should find two.
- Say "Cedar Ridge" and "Cedar Point" (they sound alike) and drill down: a project, then a level, then which equipment is there, then one piece and its tests.
- Ask about assets with no description: the agent calls them "unnamed assets". About 12% have none; 4% have no category, 2% are inactive (inactive ones are not counted).
- Ask for the issues: the agent gives how many there are and the newest. One issue has no kind and several have no note.
- Pine Bluff (archived) must never come up for anyone, though Elena administers it and the electrical contractor group is linked to it.
