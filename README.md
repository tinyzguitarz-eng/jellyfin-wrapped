# Jellyfin Wrapped (Beta)

A native **Jellyfin 12.x** plugin that generates personalized per-user **Jellyfin Wrapped** videos powered by **Tracearr** and surfaces them via a native **Jellyfin Channel (`IChannel`)**—so they appear automatically in **Moonfin**, Apple TV, Android TV, mobile apps, and Jellyfin Web.

## Features (v0.1.0-beta.1)

- **Native Jellyfin Channel (`IChannel` + `IHasCacheKey`)**: Every user sees their own personalized Wrapped video in the **Jellyfin Wrapped** channel—no web-UI hacks required, works in Moonfin and native TV/mobile clients.
- **Tracearr Public API v2 Integration**: Pulls yearly watch history and user stats directly from your Tracearr server (`/api/v2/public/users`, `/api/v2/public/history`, `/api/v2/public/users/{id}/stats`) using Bearer token auth (`trr_pub_...`).
- **Normal Yearly Stats Included**:
  - Total watch time (hours & days/hours) and total plays
  - Movies watched (total & unique) and episodes watched (total & unique shows)
  - Top 5 TV Shows, Top 5 Movies, Top 5 Genres
  - Favorite Client/Device (e.g. Moonfin), Busiest Month, Favorite Day of Week, and Biggest Binge Day
- **1080p MP4 Video Renderer**: Renders stylized gradient stat slides with embedded Roboto fonts (zero system-font dependencies) and encodes a direct-play H.264/AAC MP4 using Jellyfin's built-in FFmpeg.
- **Admin Dashboard Controls**: Test your Tracearr connection and regenerate all users' Wrapped videos on demand, plus a daily Scheduled Task.

## Installation (Jellyfin 12.x)

### Option 1: Jellyfin Plugin Repository (Recommended)

1. Open **Jellyfin Dashboard → Plugins → Repositories**.
2. Click **+** and add:
   - **Repository Name**: `Jellyfin Wrapped`
   - **Repository URL**:
     ```
     https://raw.githubusercontent.com/tinyzguitarz-eng/jellyfin-wrapped/main/manifest.json
     ```
3. Go to **Catalog**, find **Jellyfin Wrapped**, click **Install** (`0.1.0.0`), and restart Jellyfin.

### Option 2: Manual Install

1. Download `jellyfin-wrapped_0.1.0.0-beta.1.zip` from the [Releases](https://github.com/tinyzguitarz-eng/jellyfin-wrapped/releases) page.
2. Extract the contents into your Jellyfin server's `plugins/Jellyfin Wrapped/` folder.
3. Restart Jellyfin.

## Configuration

1. In **Tracearr**, go to **Settings → Public API** and create an API key (`trr_pub_...`).
2. In **Jellyfin Dashboard → Plugins → Jellyfin Wrapped**:
   - Enter your **Tracearr Base URL** (e.g. `http://tracearr:3000`)
   - Paste your **Tracearr Public API Key**
   - Click **Test Tracearr Connection** to verify connectivity
   - Click **Save**
   - Click **Generate All Wrapped Videos Now** (or run the *Generate Jellyfin Wrapped Videos* scheduled task)
3. Open **Moonfin** or **Jellyfin** and navigate to the **Jellyfin Wrapped** channel!

## Requirements

- **Jellyfin Server 12.x** (.NET 10)
- **Tracearr** with Public API v2 enabled

## Building from Source

```bash
dotnet build Jellyfin.Plugin.Wrapped/Jellyfin.Plugin.Wrapped.csproj -c Release
dotnet test Jellyfin.Plugin.Wrapped.Tests/Jellyfin.Plugin.Wrapped.Tests.csproj -c Release
```
