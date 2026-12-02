# Derail Valley AI Traffic Mod (`AITraffic`)

[![Game: Derail Valley](https://img.shields.io/badge/Game-Derail%20Valley-blue.svg)](http://www.derailvalley.com/)
[![Mod Loader: UMM](https://img.shields.io/badge/ModLoader-Unity%20Mod%20Manager-orange.svg)](https://www.nexusmods.com/site/mods/21)
[![Requires: DVSignals](https://img.shields.io/badge/Requires-DVSignals-green.svg)](https://github.com/WhistleWiz/dv-signals)
[![Requires: CommsRadioAPI](https://img.shields.io/badge/Requires-CommsRadioAPI-purple.svg)](https://github.com/fauxnik/dv-comms-radio-api)
[![Compatible: ZCouplers](https://img.shields.io/badge/Compatible-ZCouplers-blueviolet.svg)](https://github.com/mspielberg/dv-zcouplers)
[![Latest Release](https://img.shields.io/github/v/release/Killermops27/dv-ai-traffic?include_prereleases&color=brightgreen)](https://github.com/Killermops27/dv-ai-traffic/releases)
[![Nexus Mods](https://img.shields.io/badge/Nexus%20Mods-1685-orange.svg)](https://www.nexusmods.com/derailvalley/mods/1685)
[![Status: Early Alpha](https://img.shields.io/badge/Status-Early%20Alpha%20(Bugs%20Expected)-red.svg)](#disclaimer)

An autonomous AI train traffic, timetable dispatching, and player-employed AI worker system for **Derail Valley**, bringing the railway network to life with schedule-driven freight, passenger, shunting, and haulage movements.

---

> [!CAUTION]
> ### ⚠️ EXPERIMENTAL EARLY ALPHA — BUGS ARE EXPECTED!
> This mod is in **active early alpha development**. 
> **THERE ARE CURRENTLY INEVITABLE BUGS, ROUTING DEADLOCKS, AND UNEXPECTED BEHAVIORS.**
> Trains may occasionally stop unexpectedly, encounter tricky switch ladders, or miscalculate braking under extreme consist tonnages.
> **ALWAYS BACK UP YOUR SAVE FILES BEFORE TESTING.**
> We are actively patching and improving AI behaviors. Please report all reproducible issues on our [GitHub Issues](https://github.com/Killermops27/dv-ai-traffic/issues) page!

---

## 🚂 Key Features & Architecture

### 1. 👷 Player-Employed AI Worker System (Phase 2 — Feature Complete)
- **3D Station Dispatch Consoles & Diegetic Itinerary Sheets:** Desk-flush 3D Dispatch Terminals in every station office let you build multi-stop itineraries with **1-Click Auto-Fill from Coupled Jobs** and live async route, turnaround, and fee previews. Print physical **Itinerary Sheets** and activate them by pinning/dropping them in the cab, left-clicking in-cab, or via Comms Radio.
- **Multi-Stop Itineraries & Tail-Cut Wagon Drop-Offs:** Chain multiple stops with timed dwells or manual holds, and uncouple trailing wagon cuts onto double-ended intermediate tracks with automatic switch clearance checks, single-handbrake securing, angle cock isolation, and brake pipe recharge verification.
- **Autonomous Locomotive Run-Around & Reverse Shove:** Workers automatically uncouple the Head-End Traction Set (including `DE6 Slug` units), run around via an unoccupied parallel loop, recouple at `<= 5 km/h`, and depart whenever forward travel is blocked or opposite-way travel is shorter by `>= 500m`. Supports bounded On-Sight Reverse Shoves (`<= 15 km/h`) and **Destination Reverse Shoves** into dead-end/stub sidings.
- **Standalone Run-Around Order:** Aim the Comms Radio at any idle consist and order a **Standalone Run-Around** (`$150` default flat fee) without creating a Haul Task.
- **Valley-Wide Comms Radio Fleet Channel & In-Flight Orders:** Monitor active Worker Trains anywhere on the map with live telemetry (`RUN-AROUND`, `SHOVING`, `SET-OUT`, `STAGING`), issue remote orders (*Resume Run*, *Change Dest. Track*, *Hold at Next Loop*, *Emergency Stop*, *Cancel Task* with a 10s/25m 100% grace window and pro-rated refunds), and resolve 30s blocked-track alerts.
- **In-Cab Co-Pilot Touch-to-Yield & Destination Congestion Staging:** Moving any primary cab control yields authority seamlessly to the player; resume AI driving smoothly (`Ctrl+A` or Comms Radio). Workers also audit destination tracks within 2,000m and stage cleanly outside occupied station throats.
- **Auto Clear Siding Selection & Dynamic Economy:** Evaluates candidate Inbound (`-I` / `transferIn`) and Storage (`-S`) yard tracks sorted by station office proximity (`>= consist + 25m`, strict zero occupancy), computes distance/tonnage wages ($\text{Base } \$300 + \$0.06/\text{meter} + \$0.35/\text{ton}$), automates hoses/cocks/handbrakes/MU cables/engines, exempts workers from deadlock despawns, and hands back 100% manual control upon terminus arrival.

### 2. 🧠 Autonomous Virtual Engineer (`AIEngineer`)
- **Closed-Loop Speed Regulation:** Custom PID controllers modulate throttle, dynamic braking, and independent/train air brakes to track dynamic target velocities smoothly across varying terrain and gradients.
- **Speed Profile Calculation:** Generates realistic deceleration and braking curves based on upcoming track speed limits, curves (evaluated in the 2D horizontal plane using native Bezier arc approximations), red/yellow signal aspects, and station stopping points.
- **Powertrain Thermal Protection & Overheating Roll-Off:** Actively tracks engine coolant and oil temperatures across all locomotives, linearly rolling off throttle between 95°C and 105°C to prevent blown prime movers on long grades.
- **Hill-Start Decoupled 2-Stage Brake Release:** Evaluates physical cab throttle lever precharge scaled with grade (0.40–0.65). Vents train brake pipe first while holding independent brakes at 100%, smoothly graduating independent brakes only after tractive effort is established to prevent backward runaways.
- **True Traction Wheel-Slip Protection:** Decouples power slip from brake skidding, enforces a 0.50 minimum throttle floor on hill starts, and applies sanders dynamically on genuine traction slip or steep grades (> 1.5%).
- **DM3 Mechanical Shunter Automation:** Specialized automatic gear-shifting controller (`DM3TransmissionController`), neutral gear-shift brake hold, and high-power fluid coupling launches.
- **Traction Motor Over-Current Protection:** Fast amperage derating (>380A) and automatic stationary fuse reset for diesel-electrics.

### 3. 🚦 Signaling, Corridor Holding & Safety Interlocking
- **DVSignals Integration & Remote Keep-Alive:** Interacts directly with [DVSignals](https://github.com/WhistleWiz/dv-signals) for block reservation and aspect enforcement down to the 0m stop line. Includes a Harmony patch keeping distant signal controllers actively evaluating block occupancy within 1500m of AI trains, eliminating dormant false greens.
- **Player Corridor Right-of-Way & Signal Clearance:** AI respects player DVSignals reservations. If a single-track corridor is reserved by a player signal route, AI trains immediately release all switch locks and switch alignment requests to give the player full right-of-way.
- **Station Entry Signal Lockout Fix:** Resolves signal hierarchy to ensure main signals equipped with distant repeater heads are correctly recognized. AI reserves strictly one governing signal at a time, preventing downstream exit signals from locking entry signals to red.
- **Dynamic Chain-of-Switches Alignment:** Facing a red signal expands switch alignment lookahead up to 64 tracks and 3500m, proactively setting throat switches and waking signal controllers until aspects clear to green.
- **In-Block Switch Protection & Player Interlock:** Switches inside an active signal block or within 250m of an approaching train (≥ 1.5 km/h) remain locked against manual or Comms Radio player interference, playing native rejection audio if thrown.
- **Physics-Based Derailment Prevention & Tail Speed Clamping:** Evaluates centrifugal speed limits with 1800m lookahead, lowers curve speed floor to 15 km/h, clamps train speed until the entire consist clears curves, and includes comprehensive damage immunity derailment suppression.
- **Crash Recovery & World AI Car Purge:** Derailments trigger emergency shutdowns and lock releases; crashed rakes despawn automatically outside clearance range, and an in-game `Purge All AI Cars` tool cleans abandoned rolling stock without touching player trains.
- **Periodic Signal Wait Retry & Controller Wakeup:** Stopped trains at red signals run a 20s retry timer to re-request switch alignment and force DVSignals controllers to re-evaluate downstream blocks, preventing trains from being stranded indefinitely when blocks clear.
- **Dynamic Deadlock-Breaking Yield Inversion:** Physical feasibility strictly overrides nominal priority at bottlenecks and passing loop / station throats. Stationary trains blocked by obstacles yield priority, release all switch locks, and drop DVSignals reservations, allowing unblocked clearing trains to align switches to detours and vacate the line.
- **Switch Self-Occupancy Differentiation:** Switches distinguish the requesting train from external trains, eliminating false self-denials during approach while keeping points locked when bogies are directly over movable blades (<= 6.5m).
- **Double Track Crossover & Mirrored Mast Support:** Automatically accounts for inverted mast scales on Double Track crossovers, correctly resolving governing signal aspects across mirrored masts.
- **False Green Rejection:** AI engineers verify that upcoming switches within a signal's governing block are physically aligned before trusting a green aspect. Misaligned routes enforce an immediate 0 km/h stop line 15m before the signal.
- **Whole-Trainset Switch Straddle Interlocking:** Evaluates entire consists across switches (`inBranch` and all `outBranches`). Switches are strictly locked against throwing while any car body or bogie is straddling switch points, preventing switch splits and derailments.
- **Single-Track Corridor Protection:** Evaluates single-track corridors ahead of passing loops. If an opposing train is detected downstream, the train holds safely inside the passing loop outside the switch fouling envelope (with a 45m buffer) until the corridor clears.
- **Direction-Aware Corridor Arbitration:** Distinguishes opposing trains from same-direction followers, allowing consecutive trains to proceed smoothly without deadlock, while proactively yielding to approaching Worker Train route intent across multi-corridor T-junctions.

### 4. 🗺️ Network Pathfinding & Yard Protection
- **Forward Angular Continuity:** Enforces vector travel continuity (`alignment <= 0.0f`), strictly eliminating acute-angle hairpin U-turns (> 90 degrees) across switch frogs.
- **Double-Track Crossover Penalties:** Penalizes unnecessary zigzagging across parallel mainline crossovers (`CX`, `Cross`, `Xing`), maintaining smooth right-hand running.
- **Strict Intermediate Occupancy Avoidance:** Intermediate tracks occupied by rolling stock or parked cars are strictly rejected (`StrictlyAvoidOccupied = true`), preventing through-trains from crashing into occupied passing loops or yard tracks.
- **Passing Loops vs. Industrial Storage Yards:** Passing loops carry a minimal preference penalty (+350m) so clear mainlines are favored but empty loops are selected over blocked lines. Industrial storage tracks retain heavy transit penalties (+500,000m) to keep ambient freight from cutting through shunting yards.
- **Dynamic Off-Route Recovery:** If an ambient train is diverted off-path (e.g. by player switch throws), the engineer dynamically recalculates an A* recovery route forward once the rear bogie clears the diverging switch.
- **Guaranteed Obstacle Detour Routing:** Dynamic obstacle recalculation excludes blocked tracks and routes trains around stopped obstacles.
- **Zero-GC Pooled Pathfinding:** Reusable collections eliminate heap allocations and GC stutter during A* path generation.

### 5. 🔗 Automatic Multiple Unit (MU) Cable Coupling
- **Automatic MU Cables:** Adjacent locomotives and slug units (e.g. DE6 + DE6, DE2 + Slug) automatically couple both physical 3D Multiple Unit cables and logical control block propagators upon spawn and worker preparation, without requiring career license unlocks.

### 6. ⚡ Ambient Fleet Simulation & Yard Persistence
- **Interactive Encounter Trains & Passing Dispatch:** Dynamically dispatches trains to pass or meet the player along active valley corridors, backed by predictive single-track deadlock conflict checking (`PredictDeadlockConflict`).
- **Strict Passing Loop Yard Exclusion:** Industrial yard storage tracks (`[Y]`) are strictly excluded from candidate passing loops (`IsDedicatedPassingLoopTrack`), preventing passing trains from diverting into active yard ladders.
- **Instant Spline Length Pre-Checking:** Evaluates consist lengths against departure track splines mathematically in under 0.05ms (`CanConsistFitOnTrack`) before attempting physical instantiation, preventing oversized spawns and path search lockups.
- **Expanded Valley & Mining Corridors:** Timetabled corridors expanded to include Iron Mine East (`IME`), Coal Mine East (`CME`), Coal Mine (`CM`), City South (`CS`), and Forest South (`FS`/`FRS`) with precision station alias disambiguation.
- **Prototype Consist Cuts & Unit Trains:** Bulk freight (Coal, Ore, Crude Oil) has a 60% probability (35% for general freight) of spawning as a dedicated homogeneous unit train. Mixed freight rakes generate cars in realistic matching cuts/blocks of 2–4 wagons (shunter) or 3–6 wagons (regional/mainline) rather than random single-car clown trains.
- **Spawner Head-On Safety Interlock:** Analyzes candidate spawn tracks and initial 6 departure waypoints against player location, rejecting spawns within 800m of the player or heading directly toward an oncoming player within 1400m to eliminate head-on conflicts on long yard ladders (e.g. Harbor D/G).
- **Origin & Destination Anti-Repetition:** Dynamically records recent origins and destinations to prevent repetitive spawn loops from identical stations.
- **Brake Pipe Integrity & Staggered Spawning:** Pre-charges brake pipe before coupling to eliminate multiple-car brakeset warnings, closes outer angle cocks, and time-slices car instantiation across frames.
- **Frame-Cached Snapshot Occupancy:** Evaluates track occupancy in under 3ms via O(1) frame snapshots (`BuildOccupiedTracksSnapshot()`), eliminating lag spikes.
- **Station Wake-Up & Yard Persistence:** Approaching AI trains ($\approx 1200\text{m}$) dynamically activate destination yards without despawning jobs or existing rolling stock.

### 7. 🛠️ Diagnostics & Interactive Vector Map (Debug)
- **Live Performance Profiler (`PerformanceProfiler`):** Tracks rolling FPS, A* path search durations, explored node counts, slow search detections, and consist spawn timings, toggleable via `[ ⚡ Perf ]` in the Debug HUD.
- **Desktop Topology Vector Map Exporter (`TopologyMapExporter`):** Press <kbd>Ctrl</kbd> + <kbd>Shift</kbd> + <kbd>M</kbd> in Debug mode to export an interactive HTML5/SVG vector map of Derail Valley's entire rail network directly to your Desktop.

### 8. 🧩 Mod Compatibility
Built with cross-mod interoperability in mind:
- **DVSignals** *(Required)* – Signaling and block protection.
- **CommsRadioAPI** *(Required)* – Diegetic Comms Radio dispatch mode.
- **DoubleTrack** *(Strongly Recommended)* – Provides bi-directional passing capacity to minimize single-track bottlenecks.
- **Zeibach's Couplers (`ZCouplers`)** *(Supported)* – AI consists are exempted from stress-induced coupler snapping while retaining full 3D knuckle visuals, animations, and buffer spring physics.
- **Freecam / Photo Mode** *(Supported)* – 3D overhead tags and route overlays track `PlayerManager.ActiveCamera`.
- **PassengerJobs**, **PersistentJobsMod**, **SelfShunt** *(Supported)*.

---

## 🎮 Controls & Operation Guide

### Diegetic Comms Radio & Station Dispatch Console
1. **Quick Point-to-Point or Standalone Run-Around (Comms Radio):** Equip the **Comms Radio**, cycle to **AI Worker Mode** (cyan laser beam), aim at any locomotive to inspect length/mass, scroll to pick a destination (or `[Auto Clear Siding]`) or choose **Standalone Run-Around**, and pull the trigger to dispatch.
2. **Multi-Stop & Tail-Cut Planning (Station Dispatch Console):** Use the **3D Dispatch Console** on any station office desk to configure multi-stop itineraries, intermediate tail-cut set-outs, or **1-Click Auto-Fill from Coupled Jobs**, print an **Itinerary Sheet**, and activate it inside the locomotive cab or via Comms Radio.
3. **In-Flight Fleet Control & Co-Pilot:** Open **Active Fleet** on the Comms Radio from anywhere on the map to monitor telemetry or issue orders (*Resume Run*, *Change Dest. Track*, *Hold at Next Loop*, *Emergency Stop*, *Cancel Task*). Step into a worker cab and move any control lever to take manual control, then press <kbd>Ctrl</kbd> + <kbd>A</kbd> (configurable in `settings.ini`) or use Comms Radio to resume AI driving.

### Unity Mod Manager & HUD Overlays
- Press <kbd>Ctrl</kbd> + <kbd>F10</kbd> to open Unity Mod Manager and configure mod settings.
- Toggle **Debug HUD** to view real-time train status, current speed, PID output, and limiting speed factors.
- Use **[ 3D Locos ]** to toggle overhead floating nameplates.

---

## 📦 Requirements & Recommendations

### Required:
1. **[Derail Valley](https://store.steampowered.com/app/588030/Derail_Valley/)** (PC / Steam release)
2. **[Unity Mod Manager (UMM)](https://www.nexusmods.com/site/mods/21)** (v0.27.0 or newer, configured for Doorstop / Assembly Injection)
3. **[DVSignals](https://github.com/WhistleWiz/dv-signals)** installed in your `Derail Valley/Mods/` directory
4. **[CommsRadioAPI](https://github.com/fauxnik/dv-comms-radio-api)** installed in your `Derail Valley/Mods/` directory

### Strongly Recommended & Compatible:
* **[Double Track (`DoubleTrack`)](https://github.com/Chump-the-Lump/DV-DoubleTrack)**: Highly recommended for smooth traffic flow. Double track sections provide bi-directional passing capacity, significantly mitigating single-track traffic bottlenecks and deadlocks between ambient AI trains and player operations.
* **[Zeibach's Couplers (`ZCouplers`)](https://github.com/mspielberg/dv-zcouplers)**: Supported with AI stress protection.
* **[PassengerJobs](https://www.nexusmods.com/derailvalley/mods/203)**, **[PersistentJobsMod](https://www.nexusmods.com/derailvalley/mods/794)**, **[SelfShunt](https://github.com/Chump-the-Lump/DV-SelfShunter)**: Fully compatible.

---

## 🛠️ Installation

1. Download the latest **`AITraffic-v0.2.10.zip`** from the **[Releases](https://github.com/Killermops27/dv-ai-traffic/releases)** section or **[Nexus Mods](https://www.nexusmods.com/derailvalley/mods/1685)**.
2. Install via **Unity Mod Manager (UMM)**:
   - Drag and drop the downloaded `.zip` file directly into the UMM **Mods** tab, **OR**
   - Extract the `.zip` archive into your `Derail Valley/Mods/` folder so that `Info.json` is located at:
     ```text
     Derail Valley/Mods/AITraffic/Info.json
     ```
3. Start the game. Open the Unity Mod Manager interface (<kbd>Ctrl</kbd> + <kbd>F10</kbd>) to verify that `AI Traffic` is loaded with a green status indicator and configure mod settings.

---

## ⚙️ Building from Source

### Prerequisites
- **Visual Studio 2022** or **JetBrains Rider** / **MSBuild** with .NET Framework 4.8 targeting pack.
- A valid installation of **Derail Valley**.

### Build Steps
1. Clone the repository including submodules:
   ```bash
   git clone --recurse-submodules git@github.com:Killermops27/dv-ai-traffic.git
   ```
2. Open `AITraffic.csproj` or the solution in Visual Studio.
3. Configure the `DVInstallPath` property in `AITraffic.csproj` if your Steam library is located outside the default path:
   ```xml
   <DVInstallPath>C:\Path\To\SteamLibrary\steamapps\common\Derail Valley</DVInstallPath>
   ```
4. Build in **Release** configuration. The build output will package `AITraffic.dll` and `Info.json` into `bin/Release/`.
5. Run `.\package_release.ps1` in PowerShell to generate a UMM-compliant release archive at `dist/AITraffic-v<version>.zip`.

---

## 🗺️ Roadmap & Upcoming Phases

- **Phase 1 & 2 (Complete in v0.2.10):** Autonomous Ambient Traffic, DVSignals interlocking, Right-Hand Running, and the complete Player-Employed AI Worker suite (Station Dispatch Consoles, Itinerary Sheets, Multi-Stop Itineraries, Tail-Cut Set-Outs, Run-Arounds & Reverse Shoves, Co-Pilot Touch-to-Yield, and Valley-Wide Fleet Radio).
- **Phase 3 — Player Intent & Dispatch Signaling *(Next Up)*:**
  - [x] Proactive worker route-intent yielding & type-driven signal classification.
  - [ ] **Player Intent Broadcast:** Cab/radio transmitter to declare intended player route and priority ahead of departure.
  - [ ] **Proactive Outer Loop Holding:** Ambient traffic holding at outer passing loops in advance for declared player runs.
  - [ ] **Interactive Dispatcher Tablet / Map UI:** Visual valley-wide route reservations, signal setting, and live traffic monitoring.
  - [ ] **DVSignals Strict Mode Support & Wayside Dispatch Telephones:** Full "Require Reserving Signals to Clear" support and station phone booths.
  - [ ] **Timetable Schedule Manager & Spoken Radio/Cab Chatter:** Configurable station dwell schedules and diegetic worker voice callouts.
- **Phase 4 — Autonomous Yard Shunting & Classification *(Planned)*:**
  - [ ] **Automated Yard Switchers & Car Classification:** Ambient switchers sorting and classifying yard cars natively.
  - [ ] **Worker Shunting & Spotting Orders:** Break down consists and spot individual wagon cuts onto designated loading/unloading tracks.

---

## 📄 License & Acknowledgements

- Mod authored by **Killermops27**.
- Special thanks to **WhistleWiz** and the Derail Valley modding community for the `dv-signals` framework and invaluable reverse-engineering insights.
