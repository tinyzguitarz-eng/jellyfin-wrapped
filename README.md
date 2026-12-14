<p align="center">
  <img src="assets/logo.jpg" alt="Jellyfin Wrapped Logo" width="180" />
</p>

# Jellyfin Wrapped

A native **Jellyfin 12.x** plugin that generates Apple Music Replay-inspired personalized per-user **Jellyfin Wrapped** videos powered by **Tracearr**, delivered through a native **Jellyfin Channel (`IChannel`)**—so it works seamlessly across **Moonfin**, Apple TV, Android TV, mobile apps, and Jellyfin Web.

## Features (v1.0.0)

- **Native Per-User Jellyfin Channel (`IChannel`):** Every user sees only their own personalized Wrapped video in **Moonfin** and Jellyfin—with automatic channel access granting, per-user tag isolation, and **Keep in Latest Row** auto-reset so it stays pinned on Home screens until you hide it.
- **Tracearr Public API v2 Integration:** Pulls yearly watch history, server watch-time rankings, and monthly play counts directly from Tracearr (`/api/v2/public/*`).
- **Apple Music Replay-Style Animated 1080p MP4s:**
  - Frosted-glass rounded cards with staggered entrance animations, animated counters, and bar fills
  - Continuous living background motion throughout the entire video (no freeze during slide holds)
  - Smooth slide/crossfade transitions and fade-in/out — direct-play H.264/AAC MP4
- **Rich Stat Cards:**
  - **Intro / Title Card**
  - **Watch Time & Plays** with **Server Watch-Time Rank** badge (`RANK #1 OF 5 ON THE SERVER`)
  - **Top 5 TV Shows** & **Top 5 Movies**
  - **Top Genres** animated clockwise **Pie Chart** with color-coded percentage legend
  - **Viewing Habits** with an animated **12-Month Plays Line Graph**, Busiest Month, Favorite Day, and Biggest Binge Day
  - **Outro Recap**
- **Slide Studio GUI & Custom Themes:**
  - Live 16:9 PNG slide previewer using real cached user stats
  - Per-user card selection (choose which cards to include per user)
  - **4 Bundled Fonts:** `Roboto`, `Poppins`, `DM Serif Display`, `Space Mono`
  - **4 Animated Artistic Backdrops + Artistic Mix:** *Liquid Aurora Silk*, *Velvet Cinema Bokeh*, *Bioluminescent Ocean*, and *Cosmic Nebula* with continuous Ken Burns motion
  - **10 Built-in Themes** + **Save / Save As** named custom themes
- **Generate, Stage & Send Controls:** Select specific users to generate for, keep videos hidden as Drafts, then **Send Now**, **Hide / Unsend**, **Reset Watched Status**, or **Schedule** a future send date/time.

## Installation (Jellyfin 12.x)

1. Open **Jellyfin Dashboard → Plugins → Repositories**.
2. Click **+** and add:
   - **Repository Name:** `Jellyfin Wrapped`
   - **Repository URL:**
     ```
     https://raw.githubusercontent.com/tinyzguitarz-eng/jellyfin-wrapped/main/manifest.json
     ```
3. Go to **Catalog**, install **Jellyfin Wrapped (`1.0.0.0`)**, and restart Jellyfin.

## Configuration

1. In **Tracearr → Settings → Public API**, generate a Public API key (`trr_pub_...`).
2. In **Jellyfin Dashboard → Plugins → Jellyfin Wrapped**:
   - Enter your **Tracearr Base URL** and **Public API Key**, then click **Test Tracearr Connection** and **Save Settings**.
   - Customize fonts, themes, artistic backgrounds, and per-user cards in **Slide Studio**.
   - Select users and click **Generate Wrapped for Selected Users**.
   - Click **Send Now to Selected Users** (or set a **Scheduled Send Date & Time**).
3. Open **Moonfin** or **Jellyfin** and enjoy your personalized Wrapped!
