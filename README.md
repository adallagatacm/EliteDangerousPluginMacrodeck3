# Elite Dangerous — Macro Deck 3 Plugin

![License](https://img.shields.io/badge/license-MIT-blue.svg)
![Macro Deck](https://img.shields.io/badge/Macro%20Deck-3.1.2-orange.svg)
![Platform](https://img.shields.io/badge/platform-Windows%20%7C%20Linux-lightgrey.svg)
![.NET](https://img.shields.io/badge/.NET-10.0-purple.svg)

A [Macro Deck 3](https://macro-deck.app) plugin that reads Elite Dangerous journals and `Status.json` in real time and exposes the game state as Macro Deck variables.

Build live decks that react to what's happening in your cockpit: current system, docked state, FSD charge, fuel level, shields, hardpoints, mission progress, and much more — all without alt-tabbing out of the game.

## Features

- **Real-time monitoring** of Elite Dangerous journals (`Journal.*.log`) and `Status.json`
- **84 variables** across 14 categories: position, ship, status flags, Odyssey, fuel, cargo, Pips, ranks, progress, combat, missions, exploration, market, commander
- **Typed variables** — values are exposed as `bool`, `double` or `string` via `IVariableProvider`, not forced to text
- **Targeted refresh** — when state changes, the plugin asks the host to re-read only the affected variables (`RequestDefinitionRefreshAsync`), with a per-variable `refreshInterval` as a safety net
- **Incremental journal reading** — only new lines are parsed, no full re-reads
- **Session-aware** — variables that only make sense while a game session is running (fuel, cargo, flags, etc.) report `Unavailable` when the game is closed, instead of showing zeros
- **Manual resync action** to force a refresh of all variables at any time
- **Offline-safe** — if the journal folder is missing at startup, the plugin retries periodically
- **Partial-line safe** — journal lines written mid-flush are not lost
- **Cross-platform journal discovery** — Windows, Linux/Proton, and an `ED_JOURNAL_DIR` override

## Requirements

- [Macro Deck 3](https://macro-deck.app) (3.1.2 or later)
- Windows 10/11 **or** Linux (Elite Dangerous via Proton/Steam)
- Elite Dangerous (any version) with at least one session played

## Installation

### From a local `.macroDeckPlugin` package

1. Download the latest `.macroDeckPlugin` file from the [Releases](../../releases) page
2. Open **Macro Deck → Plugins**
3. Click **Install from file** and select the `.macroDeckPlugin` file
4. Enable the plugin using the toggle in the top-right corner

### From source

```bash
git clone https://github.com/adallagatacm/EliteDangerousPluginMacrodeck3.git
cd EliteDangerousPluginMacrodeck3
dotnet build
macrodeck-plugin build --source src/EliteDangerousPlugin --output ./artifacts
