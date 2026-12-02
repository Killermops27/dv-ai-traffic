# AI Traffic v0.2.10 – Phase 2 Complete: Station Dispatch Consoles, Multi-Stop Itineraries, Tail-Cut Set-Outs, Run-Around & Shoving

> 🎉 **MILESTONE: PHASE 2 (PLAYER-EMPLOYED AI WORKERS) FEATURE-COMPLETE**
> Version **v0.2.10** delivers all remaining Phase 2 features originally deferred from v0.2.9, turning Player-Employed AI Workers into a complete end-to-end railway logistics system—from diegetic station desk planning and physical itinerary paperwork to multi-stop tail-cut set-outs, autonomous locomotive run-arounds, and reverse shoves—alongside major routing, corridor interlocking, DM3 shifting, and stability upgrades.

> ⚠️ **EXPERIMENTAL ALPHA:** Always back up your save files before using or updating this mod. Report reproducible bugs on [GitHub Issues](https://github.com/Killermops27/dv-ai-traffic/issues) or the [Nexus Mods Bug Tracker](https://www.nexusmods.com/derailvalley/mods/1685?tab=bugs).

---

### 🌟 What's New in v0.2.10

#### 👷 Phase 2 Complete: Player-Employed AI Workers
* **3D Station Dispatch Consoles & Diegetic Itinerary Sheets (`[WRK-15]`):**
  * Added desk-flush **3D Dispatch Consoles** and tabletop output trays on every station office desk (with `BoxCastAll` clearance and `jobBookletSpawnSurface` protection so vanilla job booklets never spawn underneath).
  * Plan multi-leg worker runs in the **Multi-Stop Itinerary Planner**, complete with **1-Click Auto-Fill from Coupled Jobs** and non-blocking async route, turnaround, and fee previews.
  * Print pickable, pocketable **Itinerary Sheets** and activate them by pinning/dropping them in the cab, left-clicking while seated/in-cab, or via the Comms Radio.
* **Multi-Stop Itineraries & Intermediate Tail-Cut Wagon Drop-Offs (`[WRK-07]`, `[WRK-14]`):**
  * Full in-game support for multi-stop itineraries with configurable timed station dwells or indefinite manual holds awaiting Comms Radio `Resume Run`.
  * Workers can drop trailing cuts of wagons on double-ended intermediate tracks (`SetOutCutCount`), verifying entry/exit switch clearance, setting a single handbrake on the dropped cut's front car, isolating angle cocks, uncoupling, recharging the retained brake pipe (`>= 5.80 bar`), and displaying live `SET-OUT` telemetry.
* **Autonomous Locomotive Run-Around & Reverse Shove (`[WRK-13]`, `[WRK-18]`):**
  * When pulling forward is blocked or an opposite-direction route is shorter by `>= 500m`, workers autonomously run their Head-End Traction Set (including `DE6 Slug` units) around the consist via an unoccupied parallel loop (or flip a light engine), align all ladder switches, recouple at `<= 5 km/h`, recharge air brakes, and depart.
  * Added **Bounded On-Sight Reverse Shoves** (`<= 15 km/h`, `<= 1,200m` / `<= 8` tracks) to reach switchbacks or loops, plus **Destination Reverse Shoves (`[WRK-18]`)** allowing workers to pull past a throat switch and back consists cleanly into dead-end/stub destination tracks.
* **Standalone Run-Around Order (`[WRK-16]`):**
  * Aim the Comms Radio at any idle consist and order a **Standalone Run-Around** (flat `$150` `RunAroundFee` in `settings.ini`) without starting a Haul Task. Once the locomotive has swapped ends and parked safely, 100% manual control returns to the player.
* **In-Flight Destination Track Changes (`[WRK-15]`):**
  * Redirect active Worker Trains to a different track at their destination station mid-transit via the valley-wide Comms Radio Fleet channel.
* **Single Handbrake & Run-Around Safeguards (`[WRK-14]`, `[WRK-17]`):**
  * Enforced one mechanical handbrake per cut/consist (E-stop remains the sole full-consist exception), aborted fouled run-arounds safely, and improved diagnostics when loop/headshunt planning fails.

---

#### 🚦 Signaling, Corridor Interlocking & Navigation
* **Proactive Worker Route-Intent Yield & T-Junction Tokens (`[AIE-26]`):**
  * Ambient trains proactively yield at passing loops and corridors for approaching Worker Trains' planned route intent.
  * Upgraded atomic single-track corridor tokens to span multi-corridor 3-way T-junctions and enabled double-track yield-reverse maneuvers, plus enforced 42m passing loop frog clearance and cleared stale player yield holds on reroute (`[AIE-18]`).
* **Transient Active AI Pass-Through (`[RGR-13]`):**
  * Healthy moving AI trains on single-track corridors, crossovers, and station throats now incur a modest A* soft cost (`+250f` occupied / `+50f` reserved) instead of hard blocks, preventing multi-kilometer detours while keeping turnaround loops and parked tracks strictly off-limits.
* **Right-Hand Running, Goods Factory & Harbor–City South Fixes (`[RGR-07]`, `[RGR-14]`, `[RGR-15]`):**
  * Excluded short `[--]` yard stubs and Wye wedges from Pass 1 double-track pairing (`[RGR-15]`), enabled Goods Factory `C-03-LP` through-track routing (`[RGR-14]`), and resolved Harbor-to-City South routing and CS track starvation.
* **Topological Military Base Gating (`[FLT-11]`):**
  * Enclosed gated military compounds topologically and gated them by station tokens instead of brittle Road `MA`/`MB` name suffixes.
* **Crossover & Switch Stability (`[JNC-09]`, `[AIE-08]`):**
  * Prevented crossover switch flip-flops, resolved yielded worker lockouts, and removed the obsolete `RideAlongMode` setting and bypass checks.

---

#### 🚂 DM3 Shifting, Lighting, Fleet Cleanup & Shutdown Fixes
* **DM3 Load-Dependent Gear Shifting & Drive Smoothness (`[AIE-25]`):**
  * Added load-dependent DM3 gear shifting calibrated to physical 1000-RPM gear speeds, along with symmetric brake slew, FSM hysteresis, cruise grade feed-forward, and observed-failure sanding.
* **Twilight Lighting Hysteresis & Flatbed EOT Marker (`[FLT-13]`, `[FLT-14]`):**
  * Added twilight hysteresis to eliminate dawn/dusk headlight flicker, properly lit the new physical lead cab after run-around end swaps, and seated EOT markers accurately on flatbed cars.
* **Derailed AI Auto-Cleanup, Career Fee Protection & Shutdown Fix (`[FLT-15]`, `[FLT-16]`):**
  * Added automatic cleanup/purge for derailed AI consists, hardened career fee attribution so non-AI charges are never masked or misattributed, and fixed a hang keeping Steam in the "Running" state after exiting Derail Valley.
* **Codebase Terminology Alignment (`glossary.md`):**
  * Standardized internal naming and documentation around canonical terms (`SwitchController`, `HaulTask`, `DispatchConsoleManager`, `ItinerarySheet`).

---

### 📦 Requirements & Installation
1. **Derail Valley** (Latest PC / Steam release)
2. **Unity Mod Manager (UMM)** v0.27.0+
3. **DVSignals** (Required)
4. **CommsRadioAPI** (Required)
5. **Double Track** (*Strongly Recommended*)
6. **Persistent Jobs** (*Fully Compatible & Officially Supported*)

**Install:** Download **`AITraffic-v0.2.10.zip`** and drag-and-drop into UMM, or extract into `Derail Valley/Mods/`.
