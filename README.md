# TABCoopMod — 2–3 Player LAN/Steam Co-op Mod for They Are Billions

`TABCoopMod` is a serverless co-op mod for *They Are Billions* (Steam x64 v1.0.14.29). It requires no dedicated server and **does not modify the game's original exe/dll files**. It supports **2–3 players** playing Survival mode, the Campaign, and custom maps together over LAN TCP or Steam P2P. It offers two co-op styles: **shared control (Archon)** and **independent bases (Multi-Faction)**.

## Multiplayer Features

- **LAN TCP multiplayer**: No Steam lobby required. The host listens on a port (default `27099`); clients connect directly using `IP:port` or `hostname:port`. TCP tunneling services such as SakuraFRP and frp are supported.
- **Join an Archon game in progress**: A new client can connect while the host is already in a level. All players pause briefly during the join and resynchronize from a snapshot. Joining in progress is not yet supported in Multi-Faction mode. A full three-player room displays a "Room is full" message.
- **Automatic best-address selection**: If a hostname resolves to multiple IP addresses, the mod tries them in parallel and selects the address with the fastest handshake. Connection details show the IP address actually used.
- **Remember the last address**: After successfully joining or hosting, the last `IP/hostname:port` and port are saved. Use **Join Last** to reconnect next time.
- **Manual synchronization**: Use the in-game **Manual Sync (F9)** button. The host creates a new snapshot; a client requests synchronization from the host.
- **Host-stall notification**: If the host's tick has not advanced for more than 500 ms, the status bar shows which client it is waiting for (lagging tick / no report).
- **Synchronized menu pause**: Pressing ESC or clicking the menu button during a multiplayer game synchronizes the pause before opening the game menu, preventing a client from freezing the game on its own.
- **Performance HUD**: The upper-left corner displays MSPT, TPS, and host latency, and indicates whether the bottleneck is CPU, network, or a slower teammate.
- **Per-client connection details**: The lobby shows each client's connection type and estimated latency to the host.
- **Low-latency local path**: For loopback or private-LAN connections, input latency is fixed at 1 tick when network-jitter simulation is disabled. Public frp and public-LAN connections continue to adapt to actual RTT.
- This version is based on upstream `v0.2.12` and includes the performance HUD, per-client connection latency in the three-player lobby, Multi-Faction enhancements and ownership fixes, and a `Physics1uGrid` crash fix.
- `scripts/package_release.ps1` builds and creates a zip archive.

> **Important**
>
> - Stability over LAN/frp depends on the relay node and ISP routing. Validate the connection during actual gameplay.
> - All players must use the exact same build of the mod. Back up your save files before use.

---

## Two Co-op Modes

The host can switch modes in the multiplayer lobby:

### 1. Shared Control (Archon Mode)

- **Work together as one faction without interfering with each other**: 2–3 players manage the same human settlement and share resources and technology. Each player has a **fully independent camera, mouse selection, control groups 1–8, and building actions**. Each player's local control groups are also preserved after an in-game disconnect and resynchronization.
- **Ideal for**: Dividing responsibilities and managing several fronts—for example, one player handles the economy and expansion while another clears the map and defends the lines. The original Campaign, custom maps, and existing saves are also supported.

### 2. Independent Bases (Multi-Faction Mode, added in v0.2.0)

- **Build separately with independent economies and technology**: Each player has **their own Command Center, resource ledger, and technology tree**. Units and buildings are isolated by player ownership. Faction-colored rings appear beneath units, and the minimap uses faction colors (P1 blue / P2 green / P3 orange).
- **Larger maps and two spawn layouts for multiplayer**:
  - New Survival games automatically use larger maps (`360×360` for 2 players, `416×416` for 3 players) and ensure there are connected paths between bases.
  - The host can choose **Separated** spawns (develop in separate areas and meet later) or **Clustered** spawns (start close together and cooperate from the beginning).
- **Independent dynamic spawning and ecological progression for each base** (fully follows the original dynamic-noise rules, independently applied to each player's base):
  - **Original-style soft noise reduction around each base**: Only the approximately `6` tiles around each Command Center are completely cleared. Within each biome's original `MinDistanceForWeakInfected` radius, noise is reduced by `-0.5` separately. The opening pressure across difficulties and biomes remains consistent with the original game.
  - **Progressive tiers and biome tendencies around multiple centers**: The original `Medium / Strong / Powerful` tier thresholds are applied based on each tile's distance to its nearest base. High-tier infected on the outer edge (Executives, Venoms, and Harpies) have one of four seed-based mutation tendencies: **Balanced**, **HeavyArmor**, **Caustic**, or **SwarmHunter**. At the outermost distance of `>= 85` tiles, an additional **Giant** is added for every 30 high-tier infected. Existing Giants and mutants are extended outward consistently with the original rules at `>= 70` / `>= 64` tiles.
- **Multi-directional hordes and late-game concentration**: Waves 1–2 spawn independently from the outer sides of each player's base. Starting with Wave 3, attacks are distributed as `75%` split routes / `20%` two-route merges / `5%` full merges. If a regular late-game wave has more than `850` infected on one route, or the final wave has more than `1400`, excess low-tier infected are automatically concentrated into elite infected. The final wave also converts additional excess into Giants, balancing intense pressure with multiplayer frame rate.
- **Community-funded wonders and resource trading (open the co-op panel with `F7`)**:
  - **Community-funded wonders**: Major functional wonders such as the Titan's Tower support two-phase cooperative funding and construction (research + construction). Once built, wonders such as `The Spire` can provide shared energy to the whole team.
  - **Resource sharing**: Players can transfer resources through the market (20% tax by default; players may receive a dedicated "zero-tax trade" mayor).
- **Two defeat rules (selectable in the lobby)**:
  - **AllBasesLost**: If a player's last Command Center falls, their remaining units and buildings are transferred to surviving teammates. The team is defeated only when all bases are lost.
  - **AnyBaseLost**: The entire team is defeated as soon as any player's Command Center falls.

---

## Multiplayer Lobby and In-Game Features

- **Host directly from the main menu**: A **Multiplayer Co-op** entry (shortcut `K`) is added to the main menu. Players can join through Steam friend invites or use a **LAN TCP room** (the host listens on a port and clients enter `IP/hostname:port`). Use `127.0.0.1:27099` for local two-instance testing.
- **Automatic direct-connection acceleration with Steam fallback**: After entering the lobby, the mod automatically tries LAN, virtual networking, IPv6, UPnP, and STUN UDP direct connections to reduce input latency. The lobby header displays the active connection and latency. If networking is restricted, the connection seamlessly falls back to Steam P2P.
- **Version checks and ready gate**: If the players' mod versions differ, a warning appears automatically. Once all clients are ready, the host can start from the original **New Survival Game / Load Game / Custom Map** interface. The whole team can also return to the lobby.
- **Co-op gameplay experience**:
  - Teammates' colored vision rectangles are displayed on the minimap in real time.
  - Use **`Alt + Left Click`** on the ground or minimap to send a tactical ping.
  - The game follows the original pause shortcut selected by each player in the game settings (`Standard` / `WASD` / `Custom`). Alternatively, click the upper-right button to pause for everyone. Orders can still be issued while paused; resuming displays a centered countdown at the top for 3 seconds.
  - Building actions show a local ghost placement outline and resource reservation notice. Unit commands provide immediate audio feedback.
  - **Mayor synchronization**: Players at the same game stage draw from the same mayor pool. Once a player selects a mayor, the other players' dialogs close and the reward is synchronized. This also supports claiming gifted units and redeeming reward-building uses; rewards are not duplicated or missed.
  - The whole team can exit together and return to the lobby after the in-game victory or defeat screen.
- **Multiplayer New Survival "Co-op Balanced" preset**: The host can select **Co-op Balanced** or **Vanilla** in the lobby. For faster multiplayer expansion, the preset adjusts map size, starting forces, and worker count according to player count, and balances infected and wave strength by map area.

---

## Interactive Panorama Comparison of Both Modes (900% Venomous Wasteland Example)

The repository includes two **interactive panorama comparison reports** to illustrate the larger maps and spawn balance in multiplayer. Download the repository or open the HTML files locally to zoom and inspect the full maps and statistics:

- **Archon shared-control panorama report**: [`reports/panorama_comparison.html`](reports/panorama_comparison.html) | Metrics: [`reports/panorama_metrics.json`](reports/panorama_metrics.json)
- **Multi-Faction independent-bases panorama report**: [`reports/multifaction_m4_panorama_report.html`](reports/multifaction_m4_panorama_report.html) | Metrics: [`reports/multifaction_m4_panorama_metrics.json`](reports/multifaction_m4_panorama_metrics.json)

### 1. Archon Mode — VO 900% Venomous Wasteland (`Seed 202604`, Vanilla vs. 2P / 3P)

| Difficulty (`NCells` / playable width) | Starting units and extra workers | Total wandering infected | Infected town buildings | Giants / mutants |
| :--- | :---: | :---: | :---: | :---: |
| **Vanilla** `256` (`148`) | `4R + 1S` (`+0W`) | `15,652` | `81` | `6 / 12` |
| **Archon 2P** `280` (`164`) | `6R + 1S` (`+2W`) | `22,295` | `95` | `6 / 15` |
| **Archon 3P** `304` (`178`) | `6R + 2S` (`+3W, +1F`) | `25,952` | `115` | `9 / 18` |

| Vanilla (`256`) | Archon 2P (`280`) | Archon 3P (`304`) |
| :---: | :---: | :---: |
| ![VO Vanilla](reports/panoramas/vo_900_vanilla.jpg) | ![VO Archon 2P](reports/panoramas/vo_900_coop2p.jpg) | ![VO Archon 3P](reports/panoramas/vo_900_coop3p.jpg) |

### 2. Multi-Faction Mode — VO 900% Caustic Lands (`Seed 202661`, `Pop 1.5x / 80 days`, 2P / 3P × Separated / Clustered Spawns)

> Maps are expanded to `360` (2P) / `416` (3P). All bases pass connectivity checks and independently apply the original dynamic-noise safety ring. For this seed, the nearest infected were `28` tiles away and the nearest town was `40.7–56.4` tiles away. Early waves spawn independently from the outer sides of each player's base (`W1=E,W` / `E,W,N` / `E,S,N`).

| Configuration (`NCells` / playable diamond area) | Spawn distance / nearest town | Starting forces (team total) | Total wandering infected (including bosses) | Infected town buildings | Giants / mutants |
| :--- | :---: | :---: | :---: | :---: | :---: |
| **2P Separated** `360` (`62,370` tiles) | `88.1` / `47.6` tiles | `8R + 2S` | `27,007` | `157` | `8 / 12` |
| **2P Clustered** `360` (`62,370` tiles) | `20.4` / `40.7` tiles | `8R + 2S` | `27,728` | `157` | `8 / 12` |
| **3P Separated** `416` (`83,006` tiles) | `74.1` / `56.4` tiles | `12R + 3S` | `34,621` | `237` | `13 / 15` |
| **3P Clustered** `416` (`83,006` tiles) | `18.9` / `41.0` tiles | `12R + 3S` | `34,818` | `237` | `13 / 15` |

| Multi-Faction 2P Separated (`360`) | Multi-Faction 2P Clustered (`360`) | Multi-Faction 3P Separated (`416`) | Multi-Faction 3P Clustered (`416`) |
| :---: | :---: | :---: | :---: |
| ![VO MF 2P Separated](reports/panoramas_mf_m4/vo_mf2p_sep.jpg) | ![VO MF 2P Clustered](reports/panoramas_mf_m4/vo_mf2p_cls.jpg) | ![VO MF 3P Separated](reports/panoramas_mf_m4/vo_mf3p_sep.jpg) | ![VO MF 3P Clustered](reports/panoramas_mf_m4/vo_mf3p_cls.jpg) |

### 3. VO 900% Total Infected and Average Density Across All Modes (per 1,000 tiles of actual playable area)

> **Methodology**: `DXLevel.PlayableArea` is a square in isometric screen coordinates, corresponding to a playable diamond rotated 45° in world tile coordinates. The table shows regular infected within the playable diamond (excluding Giant and mutant bosses, which are listed separately in the last column).

| Mode / difficulty | Actual playable diamond (tiles) | **Regular total** | **Total density (per 1,000 tiles)** | Weak (density) | Medium (density) | Strong (density) | High-tier T3 (density) | Giants / mutants |
| :--- | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: |
| **Vanilla** (`256`) | `148×148` diamond (`30,932`) | **`15,028`** | **`485.8`** | `6,124` (`198.0`) | `1,530` (`49.5`) | `4,268` (`138.0`) | `3,106` (`100.4`) | `6 / 12` |
| **Archon 2P** (`280`) | `164×164` diamond (`37,884`) | **`24,355`** | **`642.9`** | `9,380` (`247.6`) | `1,961` (`51.8`) | `7,633` (`201.5`) | `5,381` (`142.0`) | `6 / 15` |
| **Archon 3P** (`304`) | `178×178` diamond (`44,678`) | **`29,567`** | **`661.8`** | `11,099` (`248.4`) | `2,543` (`56.9`) | `8,681` (`194.3`) | `7,244` (`162.1`) | `9 / 18` |
| **Multi-Faction 2P Separated** (`360`) | `210×210` diamond (`62,370`) | **`26,987`** | **`432.7`** | `5,695` (`91.3`) | `3,439` (`55.1`) | `4,501` (`72.2`) | `13,352` (`214.1`) | `8 / 12` |
| **Multi-Faction 2P Clustered** (`360`) | `210×210` diamond (`62,370`) | **`27,708`** | **`444.3`** | `4,718` (`75.6`) | `1,988` (`31.9`) | `6,567` (`105.3`) | `14,435` (`231.4`) | `8 / 12` |
| **Multi-Faction 3P Separated** (`416`) | `242×242` diamond (`83,006`) | **`34,593`** | **`416.8`** | `7,832` (`94.4`) | `4,128` (`49.7`) | `6,259` (`75.4`) | `16,374` (`197.3`) | `13 / 15` |
| **Multi-Faction 3P Clustered** (`416`) | `242×242` diamond (`83,006`) | **`34,790`** | **`419.1`** | `5,846` (`70.4`) | `2,374` (`28.6`) | `7,491` (`90.2`) | `19,079` (`229.9`) | `13 / 15` |

#### VO 900% Actual Outer-Ring Boundary (`d_min >= effOuterStart`): T3 Density

| Mode / difficulty | Regular total (total density) | Global T3 total (density) | Outer-ring threshold (actual outer-ring tiles) | **Actual T3 density in boundary zone (per 1,000 tiles)** | Giants / mutants |
| :--- | :---: | :---: | :---: | :---: | :---: |
| **Vanilla** (`256`) | `15,028` (`485.8`) | `3,106` (`100.4`) | `R>=70` (`15,571` tiles) | **`199.5`** | `6 / 12` |
| **Archon 2P** (`280`) | `24,355` (`642.9`) | `5,381` (`142.0`) | `R>=70` (`22,523` tiles) | **`238.9`** | `6 / 15` |
| **Archon 3P** (`304`) | `29,567` (`661.8`) | `7,244` (`162.1`) | `R>=70` (`29,317` tiles) | **`247.1`** | `9 / 18` |
| **Multi-Faction 2P Separated** (`360`) | `26,987` (`432.7`) | `13,352` (`214.1`) | `R>=60` (`41,584` tiles) | **`321.1`** | `8 / 12` |
| **Multi-Faction 2P Clustered** (`360`) | `27,708` (`444.3`) | `14,435` (`231.4`) | `R>=70` (`44,165` tiles) | **`326.8`** | `8 / 12` |
| **Multi-Faction 3P Separated** (`416`) | `34,593` (`416.8`) | `16,374` (`197.3`) | `R>=60` (`54,263` tiles) | **`301.8`** | `13 / 15` |
| **Multi-Faction 3P Clustered** (`416`) | `34,790` (`419.1`) | `19,079` (`229.9`) | `R>=70` (`63,188` tiles) | **`301.9`** | `13 / 15` |

---

## Player Installation and Usage Guide

### Requirements

- A legitimate Steam copy of *They Are Billions* (**64-bit `TheyAreBillions.exe` v1.0.14.29**).
- **Every player must install the exact same version of the mod.**

### Installation

1. Completely close the game.
2. In Steam, right-click *They Are Billions* → **Manage** → **Browse local files** to open the game's root directory.
3. **(Optional)** Back up the existing `TheyAreBillions.exe.config` outside the game directory. **Do not leave files with `.bak` / `.ori` extensions in the game root**; this triggers the game's original root-directory filename check. A legacy `.config.bak` is automatically moved by newer versions to `TABCoopMod_Logs\ConfigBackup\` when the game starts.
4. Download a release archive (for example, `TABCoopMod-v0.2.16.zip`) and extract all of its contents **directly into the game root directory**. If prompted to replace `TheyAreBillions.exe.config`, choose **Replace**.
5. Launch the game normally through Steam. The installation is successful when the **Multiplayer Co-op** button appears in the main menu.

### Quick Start

1. Select **Multiplayer Co-op** from the main menu (or press `K`).
2. **Host**: Select **Create Steam Room** or **Create LAN Room**. Choose a mode (**Archon** / **Multi-Faction**), spawn layout (Separated / Clustered), and defeat rule (All Bases Lost / Any Base Lost) at the top of the lobby. For a LAN room, enter the listening port (default `27099`).
3. **Client**: Accept the Steam invite, or select **Join LAN Room**, enter `IP:port` / `hostname:port` (SakuraFRP / frp supported), then select **Ready**.
4. Once everyone is ready, the host selects **Choose Map / Start Game**. Start a new Survival game, begin a Campaign mission, or load a save using the original game interface; everyone will join the same game.
5. In **Multi-Faction mode**, press **`F7`** in-game to open the community-funded wonders and resource-trading panel.

### Uninstallation

1. Close the game and delete `TABCoopMod.dll`, `TABCoopMod.pdb`, `0Harmony.dll`, `steam_appid.txt`, `TABCoopMod.log`, the `TABCoopMod_Logs\` directory, and `TABCoopMod_使用说明.txt` from the game's root directory.
2. Restore `TheyAreBillions.exe.config` using your original backup stored outside the game directory or `TABCoopMod_Logs\ConfigBackup\TheyAreBillions.exe.config.vanilla`. Alternatively, use Steam's **Verify integrity of game files** feature to restore the original configuration.

---

## Developer Build and Documentation Index

<details>
<summary>Expand for build commands, directory layout, and technical documentation</summary>

### Requirements and Build Commands

- Windows x64 + PowerShell + .NET SDK (mod target framework `net481-windows` / `x64`, MCP server `net10.0`) + a local Steam installation of *They Are Billions*

```powershell
# 1. After the first clone, export compile-time read-only reference assemblies from the local game installation to lib/ (does not modify game files)
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/extract_sdk.ps1

# 2. Build the Release version of the mod
dotnet build src/TABCoopMod/TABCoopMod.csproj -c Release

# 3. Package the player release as an extract-and-play archive (output to dist/)
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/package_release.ps1

# (Optional) Install or uninstall on the development machine (make sure the game is closed first)
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/install_mod.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/uninstall_mod.ps1
```

### Automatic ZIP Builds

The `Build release ZIP` GitHub Actions workflow runs on every push and can also be started manually. It builds the release package and uploads the ZIP as a workflow artifact, available from the run's **Artifacts** section for 30 days.

The workflow requires a self-hosted Windows x64 Actions runner with *They Are Billions* installed. The game's compile-time reference assemblies are not stored in this repository; the workflow extracts them from the installed game with `scripts/extract_sdk.ps1`. Register the runner under **Settings → Actions → Runners** and ensure its labels include `self-hosted`, `Windows`, and `X64`.

### Directory Structure

```text
TABCoopMod/
├── README.md                           # Project overview, gameplay features, and player guide
├── docs/                               # Engineering standards, architecture, protocol, and validation reports
├── scripts/                            # SDK extraction, build/deploy, packaging, and two-instance regression test scripts
├── lib/                                # Locally extracted read-only reference assemblies (generated by extract_sdk.ps1, gitignored)
└── src/
    ├── TABCoopMod/                     # Main mod project (.NET Framework 4.8.1, x64)
    └── TABCoopMod.Mcp/                 # Standalone automation control / MCP stdio server (.NET 10)
```

### Technical Documentation

| Document | Description |
| :--- | :--- |
| [`docs/00_DEV_GUIDE.md`](docs/00_DEV_GUIDE.md) | Engineering rules, CLR / HarmonyX troubleshooting guide, and toolchain standards |
| [`docs/01_PRD_AND_GAMEPLAY.md`](docs/01_PRD_AND_GAMEPLAY.md) | Archon mode gameplay design, state separation, and co-op rules |
| [`docs/02_ARCHITECTURE_DESIGN.md`](docs/02_ARCHITECTURE_DESIGN.md) | Injection, deterministic sandbox, command replay, and memory snapshot streaming |
| [`docs/03_REVERSE_ENGINEERING_MAP.md`](docs/03_REVERSE_ENGINEERING_MAP.md) | Reverse-engineered symbol map and native engine behavior |
| [`docs/04_NETWORK_PROTOCOL.md`](docs/04_NETWORK_PROTOCOL.md) | Transport abstraction, `DirectFastPath` UDP upgrade, packet headers, `NetCommand`, and `StateHasher` v3 |
| [`docs/05_DEVELOPMENT_ROADMAP.md`](docs/05_DEVELOPMENT_ROADMAP.md) | Phased milestones and source deliverables |
| [`docs/06_PROJECT_STATUS.md`](docs/06_PROJECT_STATUS.md) | Version history, current verified gates, and next steps |
| [`docs/07_TESTING_AND_MCP.md`](docs/07_TESTING_AND_MCP.md) | Automated replay validation, Chaos fault injection, heterogeneous hardware testing, and control-channel guide |
| [`docs/08_RTS_SYNC_COMPARISON_AND_FUTURE_OPTIMIZATIONS.md`](docs/08_RTS_SYNC_COMPARISON_AND_FUTURE_OPTIMIZATIONS.md) | Comparison of classic RTS synchronization mechanisms and future optimization evaluation |
| [`docs/09_MULTIPLAYER_BALANCE_DESIGN.md`](docs/09_MULTIPLAYER_BALANCE_DESIGN.md) | Balance design and numerical model for new multiplayer Archon Survival games |
| [`docs/10_STEAM_P2P_TEST_ANALYSIS_AND_OPTIMIZATION_PLAN.md`](docs/10_STEAM_P2P_TEST_ANALYSIS_AND_OPTIMIZATION_PLAN.md) | Cross-machine Steam P2P test analysis and four-phase optimization plan |
| [`docs/11_SYNC_OWNERSHIP_AND_VISUAL_SMOOTHING.md`](docs/11_SYNC_OWNERSHIP_AND_VISUAL_SMOOTHING.md) | Differential ownership alignment and visual interpolation for unit movement |
| [`docs/12_STEAM_P2P_BUGS_AND_FIXES_20261116.md`](docs/12_STEAM_P2P_BUGS_AND_FIXES_20261116.md) | Steam P2P testing issues and fixes (`v0.1.2` / `v0.1.3`) |
| [`docs/13_ASYNC_ALIGNMENT_AND_RESYNC_OPTIMIZATION_PLAN.md`](docs/13_ASYNC_ALIGNMENT_AND_RESYNC_OPTIMIZATION_PLAN.md) | Alignment/reload frequency optimization, asynchronous incremental repair design, and visual smoothing plan |
| [`docs/14_MULTI_FACTION_MODE_DESIGN_AND_ROADMAP.md`](docs/14_MULTI_FACTION_MODE_DESIGN_AND_ROADMAP.md) | Multi-Faction independent-bases co-op design decisions, technical architecture, and roadmap |
| [`docs/15_STEAM_P2P_BUGS_AND_FIX_PLAN_20261120.md`](docs/15_STEAM_P2P_BUGS_AND_FIX_PLAN_20261120.md) | Multi-Faction Steam P2P testing issues and fix plan (`v0.2.1`: control groups / A-key / DirectFastPath / projectile) |
| [`docs/archive/`](docs/archive/SESSION_CHANGELOG_S1_TO_S6.md) | Early root-cause reviews and historical session 1–6 development log |

</details>
