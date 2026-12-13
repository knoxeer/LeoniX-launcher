# Changelog

## 0.1B, build 2 — December 12, 2026

### Important
- The multiplayer module (`LeoniX.Multiplayer.dll`) is **not included** in this installer. To play online, add it on the Mods tab.

### New
- The launcher is now open source: https://github.com/knoxeer/LeoniX-launcher
- Tabs moved to the top: Multiplayer, Mods, Create server, Settings, About.
- Create server page, and a dashboard for your running server: addresses, players with ping, chat.
- Settings page: theme (dark or light), game launcher, voice chat (microphone, level meter, volume, push-to-talk key), logs, updates.
- About page with the authors, Knoxeer and TheVild.
- The launcher checks for a new version at startup and shows a window when there is one.

### Multiplayer tab
- Server list refresh button, a visible search indicator and automatic refresh every minute.
- Right click on a server: play, favorites, copy address, name or info.
- Server details can be selected with the mouse and copied.
- Soft animations on the connection card, the PLAY button and the line under the tabs.

### Rules
- You must choose your own nickname; PLAY is off until you do. A nickname already used on the server is refused.
- A server needs its own name, different from the listed ones. One server per computer.

### Server started from the launcher
- Players without their own nickname, or with a taken one, are not let in.
- The server log records each player's nickname, IP address and computer ID (a hash of the network card's MAC address) when the player's mod sends it.

### Other
- The interface is in English.
- Larger window buttons.

## 0.1B — December 9, 2026

- Server list with players, bots and ping.
- Create your own server, with an optional 6-digit password.
- Multiplayer is built in.
- The public server has a name: play.leonix-multiplayer.com.
- Accounts and the admin panel removed.
- Old session files and large logs are cleaned up automatically.
