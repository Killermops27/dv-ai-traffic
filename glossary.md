# Derail Valley AI Traffic — Glossary

Canonical terminology for human-agent communication in `dv_ai_traffic`, grouped by domain and sorted alphabetically within each category.

## Categories
- [Trains, Consists & Fleet](#trains-consists--fleet)
- [Tracks, Yards & Switches](#tracks-yards--switches)
- [Signaling, Interlocking & Routing](#signaling-interlocking--routing)
- [Driving Maneuvers, Holds & Recovery](#driving-maneuvers-holds--recovery)
- [Physics, Braking & Powertrain](#physics-braking--powertrain)
- [Worker Tasks, Comms Radio & Station Systems](#worker-tasks-comms-radio--station-systems)

---

## Trains, Consists & Fleet

### Ambient Train
Autonomous AI-operated **Consist** spawned by the mod to circulate along valley corridors and populate the railway network independently of the player's career economy.

### Consist
The full coupled train operated as one unit by an AI driver. Reserved for operational train composition, distinct from Derail Valley's underlying **Trainset** physics object.

### Damage Immunity
Temporary protection suppressing traction motor burnout, fuse blowouts, overheating damage, and derailment stress for **Ambient Trains** and active **Worker Trains** (cleanly removed on **Terminus Handover** or **Task Cancellation**).

### Deadlock Despawn
Automatic cleanup deletion of an **Ambient Train** that remains stalled and unmoving past the configured timeout. **Worker Trains** are strictly exempt.

### Debt Exemption
Suppression of career maintenance, fuel, sand, wear, and derailment charges for **Ambient Trains** so autonomous traffic never adds fees to the player's career ledger.

### Despawn Immunity
Permanent exemption of **Worker Trains** from **Deadlock Despawn** and automatic world purges.

### EOT Marker
Flashing red End-of-Train lantern attached to the trailing coupler of an AI **Consist**.

### Head-End Traction Set
Contiguous multiple-unit (MU) coupled group of locomotives and slugs at the front of a **Consist** (the **Lead Locomotive** plus any **MU Helpers**).

### Lead Locomotive
The front-most controlling locomotive of a **Consist** carrying the active AI driver logic.

### Military Base Gating
Career-license lock (`Military1`) preventing **Ambient Trains**, **Worker Trains**, and pathfinding routes from entering or spawning inside Military Base, Harbor Military Base, or Machine Factory Military Base until unlocked by the player. Applies to base station tracks and topologically enclosed lead tracks only; DoubleTrack-split mainline tracks named `"Road N MA/MB"` are ordinary Through Tracks and are never gated.

### MU Helper
Any trailing locomotive or slug in a **Head-End Traction Set** operating under multiple-unit control from the **Lead Locomotive**, configured with cut-out brake valve, zero **Independent Brake**, and neutral headlights.

### Passing Encounter
Sub-type of **Ambient Train** dispatched specifically onto an opposing or parallel path near the player to create realistic meets.

### Trainset
Strictly Derail Valley's underlying physics grouping of coupled rolling stock cars. For AI operational references, use **Consist**.

### Wagon Cut
A contiguous group of trailing wagons/cars separated from a **Consist** during a **Set-Out** or **Locomotive Run-Around**.

### Worker Train
A player-owned or player-assembled **Consist** dispatched via **AI Worker Mode** to execute a **Haul Task**; enjoys **Despawn Immunity** and active **Damage Immunity** until **Terminus Handover** or **Task Cancellation**.

---

## Tracks, Yards & Switches

### Balloon Loop
Track loop that turns a **Consist** 180 degrees back onto the same line without uncoupling or reversing.

### Blade Zone
The first 7.0 meters from a **Switch** root containing the movable switch blades/points; kept strictly clear across all connected branches before throwing or releasing a **Switch Lock**.

### Crossover
Short connecting track (often named `CX`, `Cross`, or `Xing`) linking parallel tracks on a **Double-Track Corridor** or station throat.

### Double-Ended Track
Any track connected at both ends so a **Consist** or **Head-End Traction Set** can enter from one end and exit from the other without reversing. Required for intermediate **Set-Outs**.

### Double-Track Corridor
Two parallel mainline running lines outside station yards, governed by **Right-Hand Running**.

### Facing Switch
A **Switch** approached from the stem (blade/point) end, where the route diverges into two or more branches.

### Frog Zone
The 35.0-meter clearance envelope along the active selected branch past a **Switch** root, protecting the frog and lead curve against external equipment.

### Inbound Track
A **Yard Track** designated for incoming/receiving deliveries (`-I` suffix).

### Junction
Strictly the underlying Derail Valley game object/API component representing a track split. For operational and conversational references to the track element, use **Switch**.

### Loading Track
A **Yard Track** designated for cargo loading/unloading (`-L` suffix).

### Outbound Track
A **Yard Track** designated for departing trains (`-O` suffix).

### Passenger Track
A **Yard Track** designated for passenger station platforms (`-P` suffix).

### Passing Loop
Double-ended auxiliary track along an open corridor or outside industrial yards used for opposing meets, overtakes, and **Corridor Holds**.

### Service Track
A **Yard Track** designated for locomotive servicing, coaling, or maintenance (`-C` suffix).

### Single-Track Corridor
Bidirectional single-line corridor between stations or **Passing Loops**, protected by **Corridor Tokens**.

### Spur
Branch or dead-end industrial/off-route track connected at only one end.

### Station Throat
The converging ladder of **Switches** and lead tracks connecting an open corridor to a station's **Through Tracks** and **Yard Tracks**.

### Storage Track
A **Yard Track** designated for car storage or shunting (`-S` suffix). Never referred to as a "siding".

### Stub Track
A dead-end **Yard Track** or **Spur** connected at only one end (buffer stop at the far end).

### Switch
Canonical term for the physical and operational track branching point where one track splits into two or more branches. Contains a 7 m **Blade Zone** and 35 m **Frog Zone**.

### Through Track
Unrestricted station mainline or designated through-running track (not a **Yard Track**), including station `--` lines and double-ended station through-connections such as Farm (`FM`) and Goods Factory (`GF` `C-03-LP`), prioritized for **Ambient Trains** and **Worker Trains** passing through stations.

### Trailing Switch
A **Switch** approached from one of its converging branches toward the stem (heel-to-point direction).

### Turntable Track
A **Yard Track** connected to a turntable or roundhouse (`-T` suffix).

### Yard Track
Any track inside a station other than a **Through Track**, subdivided by suffix into **Inbound Track** (`-I`), **Outbound Track** (`-O`), **Loading Track** (`-L`), **Storage Track** (`-S`), **Service Track** (`-C`), **Turntable Track** (`-T`), and **Passenger Track** (`-P`).

---

## Signaling, Interlocking & Routing

### Corridor Token
Direction-independent lock guarding an entire **Single-Track Corridor** between **Passing Loops** or stations, preventing opposing trains from entering concurrently.

### Distant Signal
Advance warning or repeater signal mast (reference: `Vorsignal`, `Vr 0`) that announces the aspect of the next **Governing Signal** ahead rather than controlling entry into the immediate block.

### Dynamic Detour
Real-time route recalculation around an opposing train, stationary obstruction, or red signal, permitted only for **Ambient Trains** across unoccupied tracks (**Worker Trains** never dynamically reroute without player instruction).

### Entry Signal
Mainline signal mast governing entry from an open line into a station throat.

### Exit Signal
Signal mast governing departure from a station track or yard onto an open corridor.

### Governing Signal
The next authoritative movement-permitting signal mast ahead (**Main Signal**, **Entry Signal**, **Exit Signal**, or **Shunting Signal** in yard fallback) that controls whether the train may proceed. Excludes **Distant Signals**.

### Main Signal
Primary line signal mast authorizing mainline movement (reference: `Hauptsignal`; aspects `Hp 0`, `Hp 1`, `Hp 2`).

### Pre-Signal Block (Block-0)
The immediate track and **Switch** block between a train and its next **Governing Signal**, whose **Switch Locks** remain protected even while stopped at red unless yielding or holding in **Approach Staging**.

### Right-Hand Running
Universal rule requiring trains on **Double-Track Corridors** and multi-track **Passing Loops** to travel on the right-hand track relative to their direction of travel (reference: `Rechtsfahrgebot`).

### Shunting Signal
Low-height or dwarf yard signal (reference: `Sh 1`) authorizing restricted yard or shunting movements rather than mainline line speed.

### Signal Block
Track segment bounded by signals whose occupancy and route state are tracked by `DVSignals`.

### Signal Reservation
Route reservation held through `DVSignals` on a **Governing Signal** mast to clear its aspect for an approaching train. Distinct from a physical **Switch Lock**.

### Switch Lock
Exclusive interlocking lock held on a **Switch** until the train's trailing bogie clears the **Frog Zone** (+20 m margin). Distinct from a **Signal Reservation**.

### Transient AI Pass-Through
Controlled pathfinding allowance letting trains route across single-track corridors, crossovers, and **Station Throats** temporarily occupied or reserved by healthy moving AI trains (governed at runtime by **Corridor Tokens** and signals) rather than taking multi-kilometer detours.

### Zero-Tolerance Track Occupancy
Strict routing rule forbidding any AI train from routing through or entering tracks occupied by parked rolling stock, suspended persistent-job cars, player trains, or stopped/stalled/arrived AI trains.

---

## Driving Maneuvers, Holds & Recovery

### Approach Staging
Holding outside an occupied destination **Station Throat** until the assigned receiving track is clear. May be qualified as *Ambient Approach Staging* or *Worker Approach Staging* when distinguishing the two train types.

### Bottleneck Hold
Holding in a multi-track section or **Passing Loop** prior to a converging single-track or **Switch** bottleneck so the train does not block switches or crossovers while awaiting downstream clearance.

### Co-Pilot Standby
Paused AI driving state entered upon **Player Takeover**, where the AI yields physical cab controls to the player while keeping the **Haul Task** active until resumed (`Ctrl+A` or **Comms Radio**).

### Corridor Hold
Waiting at a **Passing Loop** or multi-track boundary because the single-track corridor ahead is claimed by a **Corridor Token** or occupied by conflicting traffic.

### Cut Handbrake
The single mechanical handbrake applied to the **front car** of a **Wagon Cut** or **Consist** whenever it is secured (parking, holding, **Locomotive Run-Around**, or **Set-Out**). Exactly one per cut/consist; **Emergency Stop** is the sole permitted multi-car exception.

### Destination Reverse Shove
End-of-haul variant of **Reverse Shove** (`[WRK-18]`) where a **Worker Train** pulls forward across a destination throat trailing **Switch** onto an unoccupied pull-past stem (`>= consistLength + 24 m`), halts clear of the switch, and pushes tail-first (`<= 15 km/h`) into a **Spur**, **Stub Track**, or wrong-facing **Yard Track** (`>= consistLength + 20 m`) until the **Lead Locomotive** clears the entry switch. Selected whenever forward entry is blocked or net route savings are `>= 500 m` (excluded for intermediate **Set-Outs**).

### Locomotive Run-Around
Multi-stage turnaround maneuver where the **Head-End Traction Set** uncouples, traverses an unoccupied parallel loop around its **Wagon Cut**, recouples to the opposite end, recharges the brake pipe, and departs pulling forward.

### Off-Route Recovery
Automated reverse maneuver to back a train out from behind an unintended **Switch** onto its planned route, realign the **Switch**, and resume forward travel.

### On-Sight Shunting Mode
Cautious low-speed driving mode (<= 15 km/h) that restricts alignment to one **Switch** ahead and holds short of unaligned switches; never permits entering occupied tracks.

### Player Takeover
Immediate yield of physical cab controls to the player upon touching any cab lever or throttle/brake control, placing the AI into **Co-Pilot Standby**.

### Player Yield Hold
Patient 120-second hold at a **Main Signal** triggered when a player throws a contended downstream **Switch**, releasing downstream **Switch Locks** and **Signal Reservations** until the timer expires.

### Reverse Shove
Bounded backward pushing maneuver (<= 15 km/h, <= 1,200 m / <= 8 tracks) used either at origin/waypoint departure to push a **Consist** back to a switchback **Switch** or **Double-Ended Track** for a **Locomotive Run-Around**, or at destination arrival as a **Destination Reverse Shove**.

### Spur Escape
Single-switch forward/reverse pull-out maneuver used to exit a **Stub Track** or **Spur** onto the mainline.

### Terminus Handover
Clean automatic return of 100% manual control, lighting, and non-immune vehicle status to the player upon verified **Terminus Stop** at the final destination.

### Terminus Stop
Final verified arrival state at a destination track (stationary >= 2.0 s with rear bogie clear on the destination track), with brakes and a single handbrake secured and zero further AI control writes.

### Waypoint Dwell
Intermediate stop at a station between **Itinerary Legs**, either for a configured timer or an indefinite hold awaiting player resume via **Comms Radio** **In-Flight Commands**.

### Yield Reverse
Multi-stage emergency protocol on a **Single-Track Corridor** where an AI train halts against an opposing standoff, sounds three horn blasts, sets marker lights, backs into the nearest clear **Passing Loop**, and holds until the corridor clears.

---

## Physics, Braking & Powertrain

### Balanced Air Bleed
Progressive venting of the **Train Brake** pipe during a **Hill Launch** once physical throttle reaches **Equilibrium Throttle**, preventing backward roll while avoiding brake-dragged stalls.

### Breaker/Fuse Auto-Reset
Automated recovery cycle that zeroes traction load, repairs damaged powered wheelsets, resets blown fuses, and cycles tripped circuit breakers across all locomotives in a **Consist**.

### Clean Start
Stage 1 of a **Hill Launch**: initial launch attempt without sanders.

### Dynamic Brake
Traction-motor electric braking on equipped locomotives; disabled automatically during **Wheel Slide** or **Dynamic Brake Thermal Cut**.

### Dynamic Brake Thermal Cut
Temporary shutdown of **Dynamic Brake** authority above high traction temperature thresholds, shifting braking demand to the **Train Brake** until temperatures cool.

### Equilibrium Throttle
Calculated throttle setting required to balance gravity and rolling resistance on the current track grade before bleeding the **Train Brake** during a **Hill Launch**.

### Grade Retreat
Stage 3 of a **Hill Launch**: intentional, controlled backward descent to a flatter grade (< 0.5% or max 200 m) after **Sanded Retry** fails, preparing for a **Momentum Run-Up**.

### Hill Launch
Five-stage incline departure sequence used when starting on grades >= 0.15%: **Clean Start** -> **Sanded Retry** -> **Grade Retreat** -> **Momentum Run-Up** -> **Permanent Stall**.

### Hill Stagnation
Failure to achieve sustained forward acceleration or physical ground displacement under throttle on an upgrade, driving escalation through the **Hill Launch** stages.

### Independent Brake
Locomotive-only air brake; strictly reserved as a static holding brake when stopped (< 0.2 km/h) and never applied while moving or during **Unintended Rollback** arrest.

### Momentum Run-Up
Stage 4 of a **Hill Launch**: aggressive re-launch from a flatter section following a **Grade Retreat**, using continuous sanding and accelerated **Balanced Air Bleed** to carry kinetic momentum up the grade.

### Overcurrent Governor
Closed-loop traction current limiter that smoothly slews throttle authority downward as motor amperage approaches locomotive-specific soft/hard ceilings.

### Overheat Cut
Protective throttle cutoff triggered when traction or engine temperature exceeds the overheat threshold, holding throttle at zero until cooled.

### Permanent Stall
Stage 5 (terminal failure state) of a **Hill Launch** when **Momentum Run-Up** fails to clear the grade; secures the train and notifies the player that helper power or intervention is needed.

### Rollback Arrest
Three-tier braking escalation (micro-drift proportional air brake, zero-throttle incline clamp, runaway air clamp) that stops **Unintended Rollback** without applying the **Independent Brake** while moving.

### Sanded Retry
Stage 2 of a **Hill Launch**: retry using sanders (continuous while launch is failing, intermittent once moving).

### Thermal Derate
Progressive reduction of maximum throttle authority as traction or engine temperature rises between warning and overheat thresholds.

### Train Brake
Continuous automatic pneumatic air brake acting through the brake pipe across every coupled car in the **Consist**.

### Unintended Rollback
Accidental backward movement down a grade against the train's intended travel direction, countered by **Rollback Arrest**. Distinct from intentional **Grade Retreat**.

### Wheel Slide
Braking lockup where wheelsets skid along the rail (detected across all cars in the **Consist** and mitigated by **Wheel Slide Protection (WSP)**). Distinct from **Wheel Slip**.

### Wheel Slide Protection (WSP)
Anti-skid braking safeguard that detects **Wheel Slide** across all cars in a **Consist**, cuts **Dynamic Brake**, applies sand, and caps brake authority so locked wheels regain rotation.

### Wheel Slip
Traction loss where powered locomotive drive axles spin faster than rail speed under throttle. Distinct from **Wheel Slide**.

---

## Worker Tasks, Comms Radio & Station Systems

### 3D Dispatch Console
Compact desk-flush 3D terminal spawned on the left side of every station office desk featuring clickable buttons, a live procedural bitmap screen, a flush tabletop Output Tray, and a reserved booklet-exclusion strip on `jobBookletSpawnSurface`. Supports local (`<= 600 m`) or All-Valley locomotive selection, multi-stop **Itinerary** editing (up to 6 stops), **Auto-Fill**, **Auto Clear Siding** or explicit track selection, **Waypoint Dwell** presets (`5 s`, `30 s`, `60 s`, `120 s`, or manual hold), **Set-Out** cut counts, **Async Route Preview**, and printing physical **Itinerary Sheets**.

### Active Fleet
Valley-wide list view in **Comms Radio** **AI Worker Mode** showing all active **Worker Trains** for remote status monitoring and control.

### AI Worker Mode
Diegetic **Comms Radio** mode used to inspect player **Consists**, dispatch **Worker Trains** on **Haul Tasks**, activate **Itinerary Sheets**, view the **Active Fleet**, and issue **In-Flight Commands**.

### Async Route Preview
Non-blocking background pathfinding, turnaround badge (`RUN-AROUND` / `SHOVING`), **Auto Clear Siding** track resolution, distance, and **Dispatch Fee** calculation displayed on the **3D Dispatch Console** before printing an **Itinerary Sheet**.

### Auto Clear Siding
Automatic destination track selection mode on the **3D Dispatch Console** and in **Comms Radio** **AI Worker Mode** that evaluates candidate receiving (**Inbound Track**, `-I`) and **Storage Track** (`-S`) tracks sorted by proximity to the station office, requiring consist length + 25 m clearance and **Zero-Tolerance Track Occupancy**.

### Auto-Fill
One-click **3D Dispatch Console** function that inspects coupled trailing wagons' active vanilla **Jobs**, groups contiguous rear-to-front **Wagon Cuts** by destination station and track (respecting **Military Base Gating**), and populates **Itinerary Legs** and **Set-Out** cut counts automatically.

### Blocked Menu
Escalation menu in **Comms Radio** **AI Worker Mode** triggered when a **Worker Train** is obstructed for more than 30 seconds, offering timed waits, bypass reroutes, backup to a **Passing Loop**, or **Task Cancellation**.

### Comms Radio
Vanilla Derail Valley handheld laser-pointer radio device used for remote world actions (such as throwing **Switches**, spawning/clearing rolling stock, and rerailing). In `dv_ai_traffic`, `CommsRadioAPI` adds the cyan-laser `AI WORKER` channel (**AI Worker Mode**), enabling consist inspection, **Itinerary Sheet** activation, **Worker Train** dispatch, and remote **Active Fleet** / **In-Flight Commands**; the mod also reuses its warning chime for worker alert pings and respects its switch-setter beam against **Switch Locks** (triggering **Player Yield Hold** only on actual throws, never on hover).

### Dispatch Fee
Upfront wage deducted from the player's wallet when dispatching a **Worker Train** (\$300 base + \$0.06/m + \$0.35/t per leg, using projected post-**Set-Out** consist length and mass), with a 10 s / 25 m 100% grace-period refund and pro-rated variable/pending-leg refunds upon **Task Cancellation**.

### Haul Task
A player-paid, point-to-point or multi-stop delivery assignment executed by a **Worker Train**.

### In-Flight Commands
Remote **Comms Radio** actions available for an active **Worker Train** from **Active Fleet**: Resume Run, Change Dest. Track, Hold at Next Loop, Emergency Stop, **Blocked Menu**, and **Task Cancellation**.

### Itinerary
Multi-stop route plan for a **Haul Task** (planned via the **3D Dispatch Console** onto an **Itinerary Sheet**, or via **Comms Radio**), composed of sequential **Itinerary Legs**.

### Itinerary Leg
A single station-to-station segment within an **Itinerary**, optionally ending with a **Waypoint Dwell** or a **Set-Out** (manually configured or populated via **Auto-Fill**).

### Itinerary Sheet
Physical, pickable/pocketable paper dispatch document printed into the **3D Dispatch Console** Output Tray (`Draft`, `Active`, `Completed`, `Cancelled` states; excluded from vanilla storage serialization). Activated by dropping/pinning inside a locomotive cab, cab Left-Click, HUD prompt, or **Comms Radio** **AI Worker Mode** to dispatch the **Haul Task**.

### Job
Reserved strictly for vanilla Derail Valley procedural station jobs (never used for **Haul Tasks**).

### Set-Out
Intermediate **Itinerary Leg** operation in which a **Worker Train** enters a **Double-Ended Track**, secures a single handbrake on a trailing **Wagon Cut**, uncouples it clear of switches, verifies retained brake pipe pressure, and continues with the remaining cars.

### Standalone Run-Around Order
Comms Radio **AI Worker Mode** order that executes a **Locomotive Run-Around** on an idle consist **without** a **Haul Task**, destination or **Itinerary**: the **Head-End Traction Set** loops around its **Wagon Cut**, recouples, recharges the brake pipe, parks the consist with exactly one handbrake and returns manual control. Charged at a flat non-refundable fee (`[Economy] RunAroundFee`, default `$150`) and cancellable through its radio monitor screen (`CANCEL ORDER`).

### Station Wake-Up
Track-aware activation of destination station job spawning as a **Worker Train** approaches (~1,200 m), while protecting tracks occupied by AI equipment from vanilla cleanup.

### Task Cancellation
Manual abort of an active **Haul Task**, halting the train, tearing down AI worker components, returning manual control to the player, and issuing any pro-rated **Dispatch Fee** refund.
