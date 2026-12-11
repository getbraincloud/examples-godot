# Relay Test App

NOTE: This example requires Godot (.NET) version 4.3

This example demonstrates brainCloud's Matchmaking and Relay services.

It is a simple "game" in which players can view each other's mouse movement and clicks via Relay messages.

It's also cross-platform! Check out the web-based version here: [React RelayTestApp](http://ec2-18-219-26-183.us-east-2.compute.amazonaws.com:3004/)

Open the "brainCloud" dock in the Godot editor and log in to configure your App ID and App Secret — they're saved (encoded) into `addons/braincloud/braincloud.cfg`, which `BrainCloudWrapper.Init()` reads automatically.

## Custom room server

The same project also builds a headless room server (`Server/RoomServer.tscn`). Lobby types hosted on it play the same CursorParty match, but the server owns it: it validates each player's lobby passcode, forwards movement and shockwaves, keeps the splotch canvas for players who join in progress, runs the 90 second round and sends the coverage results. The client picks the transport from `ROOM_READY`: a `9000/tcp` entry in `connectData.secureUrls` (dialed as given) or `connectData.ports` means the room server, otherwise brainCloud Relay.

### Build and push

Requirements: Godot 4.7 .NET with its Linux export templates, and Docker logged in to Docker Hub.

```
set GODOT=C:\path\to\Godot_v4.7.2-stable_mono_win64_console.exe
Server\build_and_push.bat <env> [image]
```

`build.bat` in the project folder wraps this and the client exports in a menu.

`env` is the brainCloud environment the server talks to: `prod` (`api.braincloudservers.com`), another environment name (`api.<env>.braincloudservers.com`), or `all`. The script exports the `CursorParty_RoomServer` preset (Linux, `roomserver` feature tag) to `build/roomserver` once, then builds `Server/Dockerfile` around it for each environment with that environment's S2S URL (`S2S_URL`, `BC_ENV`) and pushes it as `image:<env>`. The image defaults to `%ROOMSERVER_IMAGE%`. Set `DOCKERHUB_USERNAME` and `DOCKERHUB_TOKEN` to log in as part of the script.

The image holds no credentials. brainCloud passes the app id, server name and server secret to the container from that environment's server settings.

### brainCloud setup

Repeat for each environment:

1. Create an S2S server for the app (server name and secret). brainCloud passes these to the container.
2. Create a room server that runs that environment's image (`image:<env>`), with container port `9000/tcp`.
3. Create a lobby type that uses that room server. For rematches, leave `disbandOnStart` off; turn on `allowJoinInProgress` to let players join a running match.
4. Add the lobby type to the `AllLobbyTypes` global property so it shows in the lobby type dropdown.

### What the server does

On launch it reads `APP_ID`, `SERVER_NAME`, `SERVER_SECRET`, `LOBBY_ID` and the S2S endpoint (`S2S_URL` from the image, else `SERVER_HOST`/`SERVER_PORT`), authenticates, waits for the lobby when Pre-Ready Launch is on, reads the lobby with `GET_LOBBY_DATA`, starts listening and calls `SYS_ROOM_READY`. A player is accepted only when their cxId and passcode match a lobby member; players who joined after launch are checked with `SYS_GET_LOBBY_MEMBER`. It sends `SYS_ROOM_KEEP_ALIVE` at the lobby's rate, `SYS_MEMBER_LEFT` when a player drops, and `SYS_ROOM_STOPPED` when the round ends or everyone has left, so the lobby can start the next round.

Optional environment: `LISTEN_PORT` (9000), `MEMBER_TIMEOUT` (30s to wait for lobby members), `CONNECTION_TIMEOUT` (10s), `END_MATCH_TIMEOUT` (2s), `S2S_LOGGING=true`.

To run it outside Docker, set those variables (including `S2S_URL` for the environment; it defaults to prod) and start Godot headless on the server scene:

```
godot --headless --path . res://Server/RoomServer.tscn
```

### Wire protocol

WebSocket text frames, JSON. Coordinates are normalized 0 to 1, as on Relay.

| Direction | Message |
|---|---|
| client to server | `{"op":"connect","data":{"lobbyId","cxId","passcode"}}` (first message) |
| server to client | `{"op":"connected","data":{"cxId","ownerCxId","round","elapsedMs","durationMs"}}` or `{"op":"error","data":{"reason"}}` |
| client to server | `move` `{x,y}`, `shockwave` `{x,y,angle}` with optional `"to":[cxIds]`, `relay_ping` `{ping}`, `ping` `{t}`, `end_match` (lobby owner only) |
| server to client | the same game ops with `"from":cxId`, `pong`, `splotch_sync`, `match_result` |
| server to client | `{"sys":true,"op":"CONNECT"/"DISCONNECT"/"MIGRATE_OWNER"/"END_MATCH","cxId"}` |
