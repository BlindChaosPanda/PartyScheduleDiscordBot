# PartyBot

A Discord session and event scheduler bot built with C#, .NET, Discord.Net, and SQLite. It lets server members schedule gaming sessions or community events, automatically provisions private voice channels when sessions start, and gives party creators an owner-only control panel inside the voice channel—without requiring server moderator permissions.

---

## Features

- **Slash Command Scheduling (`/schedule`)**:
  - Schedule sessions or general events (e.g., gaming nights, `"Cinema evening"`) with a **title**, **date/time** (with `Europe/Riga` time autocomplete), **max participants** (`2–50`), and an optional **description**.
  - Enforces a single active/pending session per organizer per server to prevent spam.
- **Interactive RSVP Cards (`#game-sessions`)**:
  - Automatically creates and manages a read-only `#game-sessions` channel for session cards.
  - Supports **Join**, **Leave**, and **Cancel** buttons prior to start.
- **Automated Session Start & Private Voice Provisioning**:
  - Background scheduler checks every 30 seconds for due sessions.
  - Creates a private voice channel (`🔒 <Title>`) hidden and locked for `@everyone`, granting explicit `ViewChannel` and `Connect` access to registered participants and the organizer.
  - Sends direct message notifications with a direct voice channel link when a session begins.
  - Automatically cleans up empty voice channels and session cards after 5 minutes of inactivity.
- **Owner-Only Voice Control Panel**:
  - Posts an interactive control panel inside the voice channel's text chat restricted strictly to the session creator:
    - **🔒 Private**: Hidden and locked for `@everyone`.
    - **👀 Visible (Locked)**: Visible in the channel list, but requires approval to join.
    - **🔓 Unlock**: Visible and open for anyone to join.
- **Late-Join Request Workflow**:
  - Started session cards feature a **Request to join** button.
  - Sends an approval embed (**Accept** / **Decline**) to the creator inside the voice channel.
  - Accepting a request when the party is full automatically increases `MaxPlayers` and updates the voice channel's user limit.

---

## Tech Stack

- **Language & Runtime**: C# / .NET
- **Discord Library**: [Discord.Net](https://github.com/discord-net/Discord.Net) (Interactions & Gateway)
- **Database**: SQLite via Entity Framework Core (`Microsoft.EntityFrameworkCore.Sqlite`)

---

## Project Structure

```text
PartyBot/
├── Program.cs            # Bot entry point, gateway configuration, and slash command registration
├── PartyModule.cs        # Slash commands (/schedule), autocomplete, and button interaction handlers
├── SessionScheduler.cs   # Background loop for starting due sessions and cleaning up empty channels
├── GameSession.cs        # Entity Framework model representing scheduled and active sessions
├── BotDbContext.cs       # SQLite database context (partybot.db)
└── TestModule.cs         # Utility slash command (/ping)
```

---

## Prerequisites

- [.NET 8 SDK](https://dotnet.microsoft.com/download) (or matching .NET runtime for deployment)
- A Discord Bot Token from the [Discord Developer Portal](https://discord.com/developers/applications)

### Required Bot Permissions & Intents

1. **Gateway Intents** (Developer Portal → Bot):
   - Default Guilds & Voice States (no privileged `GuildMembers` intent required).
2. **Server Permissions**:
   - `View Channels`
   - `Send Messages`
   - `Embed Links`
   - `Manage Channels` (to create/delete `#game-sessions` and temporary voice channels)
   - `Manage Roles` (to set `@everyone` and participant permission overwrites on bot-created channels)
   - `Manage Messages` (to clean up session cards)

---

## Getting Started

### 1. Clone the Repository

```bash
git clone https://github.com/<your-username>/PartyBot.git
cd PartyBot
```

### 2. Set the Environment Variable

**Windows (PowerShell):**
```powershell
$env:DISCORD_TOKEN="your-bot-token-here"
```

**Linux / macOS:**
```bash
export DISCORD_TOKEN="your-bot-token-here"
```

### 3. Run the Bot

```bash
dotnet run
```

On first startup, the bot automatically creates `partybot.db` in the application's base directory and registers global slash commands (`/schedule` and `/ping`).

---

## Usage

1. **Schedule a Session**:
   ```text
   /schedule title: Cinema evening datetime: 2026-12-07 20:00 max-players: 6 description: Bring snacks!
   ```
2. **RSVP**: Members click **Join** or **Leave** on the embed posted in `#game-sessions`.
3. **Start**: At the scheduled time, the bot creates a private voice channel, DMs participants, and updates the `#game-sessions` card to `🟢 [STARTED]`.
4. **Manage Access**: Inside the voice channel chat, the creator can toggle **🔒 Private**, **👀 Visible (Locked)**, or **🔓 Unlock**, and approve or decline late joiners.
5. **Cleanup**: The creator (or a server administrator) can click **Cancel** at any time, or the bot will automatically delete the voice channel and card after it remains empty for 5 minutes.

---

## Production Deployment (Linux `systemd`)

1. Publish a release build:
   ```bash
   dotnet publish -c Release -r linux-x64 --self-contained true -o ./publish
   ```
2. Copy the contents of `./publish` to `/opt/partybot` on your server.
3. Create `/etc/systemd/system/partybot.service`:
   ```ini
   [Unit]
   Description=PartyBot Discord Scheduler
   After=network.target

   [Service]
   WorkingDirectory=/opt/partybot
   ExecStart=/opt/partybot/PartyBot
   Restart=always
   RestartSec=5
   Environment=DISCORD_TOKEN=your-bot-token-here

   [Install]
   WantedBy=multi-user.target
   ```
4. Enable and start the service:
   ```bash
   sudo systemctl daemon-reload
   sudo systemctl enable --now partybot
   ```

> **Note:** When deploying updates, preserve `/opt/partybot/partybot.db` so active and upcoming sessions are retained across restarts.