using BrainCloud.JsonFx.Json;
using Godot;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// Headless CursorParty room server, launched by brainCloud for lobby types hosted on a custom
/// room server. Players connect over WebSocket (port 9000/tcp) with the passcode brainCloud gave
/// them in ROOM_READY. The server owns the match: it forwards moves/shockwaves, keeps the splotch
/// canvas for join-in-progress, ends the round and sends the coverage results.
///
/// brainCloud passes APP_ID, SERVER_NAME, SERVER_SECRET, LOBBY_ID and SERVER_HOST/SERVER_PORT
/// (the S2S endpoint) as environment variables. See README.md for the wire protocol.
/// </summary>
public partial class RoomServer : Node
{
	private const int DefaultListenPort = 9000;
	private const string DefaultS2SUrl = "https://api.braincloudservers.com/s2sdispatcher";
	private const int SplotchSyncChunk = 200;
	private const int PeerBufferBytes = 1 << 20;
	private const long CloseGraceMs = 2000;
	private const long ShutdownDeadlineMs = 5000;

	private class LobbyMember
	{
		public string CxId;
		public string Passcode;
		public string Name;
		public int ColorIndex;
		public bool Expected;      // in the lobby when the server launched, so we wait for them
		public bool EverConnected;
	}

	private class Peer
	{
		public WebSocketPeer Ws;
		public LobbyMember Member;  // null until the passcode is validated
		public long OpenedAtMs;
		public long LastRecvMs;
		public bool Validating;     // waiting on SYS_GET_LOBBY_MEMBER
		public bool Dropped;
		public long DroppedAtMs;
	}

	private class Splotch
	{
		public float X, Y, Angle;
		public int ColorIndex;
		public long TimeMs;
		public string CxId;
	}

	private enum Phase { Starting, Listening, Stopping }

	// Settings
	private string _appId, _serverName, _serverSecret, _lobbyId, _s2sUrl;
	private int _listenPort;
	private long _memberTimeoutMs, _connectionTimeoutMs, _endMatchTimeoutMs;

	private BrainCloudS2S _s2s;
	private BrainCloudS2SPrl _prl;
	private TcpServer _listener;
	private Phase _phase = Phase.Starting;

	// Lobby
	private readonly Dictionary<string, LobbyMember> _members = new();
	private string _ownerCxId = "";
	private int _round;
	private bool _disbandOnStart;
	private bool _allowJoinInProgress;
	private long _keepAliveMs;
	private bool _roomReadySent;

	// Match
	private readonly List<Peer> _peers = new();
	private readonly List<Splotch> _splotches = new();
	private long _readyAtMs, _lastKeepAliveMs, _matchStartMs, _resultsSentAtMs, _endMatchAtMs;

	// Shutdown
	private readonly Queue<Dictionary<string, object>> _shutdownRequests = new();
	private long _quitAtMs;
	private int _exitCode;

	public override void _Ready()
	{
		Engine.MaxFps = 60;
		Log($"CursorParty room server (brainCloud client {BrainCloud.Version.GetVersion()})");

		_appId = Env("APP_ID");
		_serverName = Env("SERVER_NAME");
		_serverSecret = Env("SERVER_SECRET");
		_lobbyId = Env("LOBBY_ID");
		_s2sUrl = ResolveS2SUrl();
		_listenPort = EnvInt("LISTEN_PORT", DefaultListenPort);
		_memberTimeoutMs = EnvInt("MEMBER_TIMEOUT", 30) * 1000L;
		_connectionTimeoutMs = EnvInt("CONNECTION_TIMEOUT", 10) * 1000L;
		_endMatchTimeoutMs = EnvInt("END_MATCH_TIMEOUT", 2) * 1000L;

		Log($"ENV={Env("BC_ENV")} APP_ID={_appId} SERVER_NAME={_serverName} LOBBY_ID={_lobbyId} S2S={_s2sUrl} PORT={_listenPort}");

		if (string.IsNullOrEmpty(_appId) || string.IsNullOrEmpty(_serverName) ||
			string.IsNullOrEmpty(_serverSecret) || string.IsNullOrEmpty(_lobbyId))
		{
			GD.PrintErr("Missing required environment: APP_ID, SERVER_NAME, SERVER_SECRET, LOBBY_ID");
			Quit(1);
			return;
		}

		_s2s = new BrainCloudS2S();
		_s2s.Init(_appId, _serverName, _serverSecret, true, _s2sUrl);
		_s2s.LoggingEnabled = Env("S2S_LOGGING") == "true";
		_s2s.Authenticate(OnAuthenticated);
	}

	public override void _Process(double delta)
	{
		_s2s?.RunCallbacks();
		_prl?.Update();

		long now = NowMs();
		if (_phase == Phase.Stopping)
		{
			PollPeers(now);
			if (now >= _quitAtMs) Quit(_exitCode);
			return;
		}
		if (_phase != Phase.Listening) return;

		AcceptConnections(now);
		PollPeers(now);
		TickKeepAlive(now);
		TickMatch(now);
		TickIdle(now);
	}

	// ─────────────────────────────────────────────────────────────────────────
	// brainCloud lifecycle: auth -> (PRL) -> lobby data -> listen -> SYS_ROOM_READY
	// ─────────────────────────────────────────────────────────────────────────

	private void OnAuthenticated(string responseString)
	{
		if (StatusOf(Parse(responseString)) != 200)
		{
			GD.PrintErr($"S2S authentication failed: {responseString}");
			Quit(1);
			return;
		}
		Log("S2S authenticated");

		if (BrainCloudS2SPrl.IsPreReadyLaunch())
		{
			// PRL sends SYS_ROOM_SESSION_STARTED itself.
			_prl = new BrainCloudS2SPrl();
			_prl.Start(_s2s, _lobbyId, proceed =>
			{
				if (proceed) RequestLobbyData();
				else Shutdown(0, "pre-ready launch ended without the lobby starting");
			});
			return;
		}

		if (!string.IsNullOrEmpty(Env("SERVER_ID")))
		{
			S2S("roomServer", "SYS_ROOM_SESSION_STARTED", SessionData(), null);
		}
		RequestLobbyData();
	}

	private void RequestLobbyData()
	{
		S2S("lobby", "GET_LOBBY_DATA", new Dictionary<string, object> { { "lobbyId", _lobbyId } }, response =>
		{
			if (StatusOf(response) != 200 || response["data"] is not Dictionary<string, object> lobby)
			{
				CancelLaunch("GET_LOBBY_DATA failed");
				return;
			}
			LoadLobby(lobby);
			StartListening();
		});
	}

	private void LoadLobby(Dictionary<string, object> lobby)
	{
		_ownerCxId = Str(lobby, "ownerCxId");
		_round = lobby.ContainsKey("round") ? Convert.ToInt32(lobby["round"]) : (int)(NowMs() / 1000 % int.MaxValue);
		_keepAliveMs = lobby.ContainsKey("keepAliveRateSeconds") ? Convert.ToInt64(lobby["keepAliveRateSeconds"]) * 1000 : 0;

		var rules = Obj(Obj(lobby, "lobbyTypeDef"), "rules");
		_disbandOnStart = Bool(rules, "disbandOnStart");
		_allowJoinInProgress = Bool(rules, "allowJoinInProgress");

		foreach (var json in Objs(lobby.GetValueOrDefault("members")))
		{
			var member = ParseMember(json);
			if (member == null) continue;
			member.Expected = true;
			_members[member.CxId] = member;
		}

		Log($"Lobby round {_round}: {_members.Count} member(s), owner {_ownerCxId}, " +
			$"disbandOnStart={_disbandOnStart}, allowJoinInProgress={_allowJoinInProgress}, keepAlive={_keepAliveMs / 1000}s");
	}

	private void StartListening()
	{
		_listener = new TcpServer();
		Error err = _listener.Listen((ushort)_listenPort);
		if (err != Error.Ok)
		{
			CancelLaunch($"Could not listen on port {_listenPort}: {err}");
			return;
		}
		_phase = Phase.Listening;
		Log($"Listening for WebSocket connections on {_listenPort}");

		S2S("lobby", "SYS_ROOM_READY", new Dictionary<string, object> { { "lobbyId", _lobbyId } }, response =>
		{
			if (StatusOf(response) != 200)
			{
				CancelLaunch("SYS_ROOM_READY failed");
				return;
			}
			_roomReadySent = true;
			_readyAtMs = _lastKeepAliveMs = NowMs();
			Log("Room ready");
		});
	}

	// Launch failed before players could join: disband the lobby so nobody waits on us.
	private void CancelLaunch(string reason)
	{
		GD.PrintErr(reason);
		_shutdownRequests.Enqueue(Request("lobby", "SYS_ROOM_CANCELLED",
			new Dictionary<string, object> { { "lobbyId", _lobbyId }, { "msg", reason } }));
		Shutdown(1, reason);
	}

	private void TickKeepAlive(long now)
	{
		if (_disbandOnStart || _keepAliveMs <= 0 || !_roomReadySent) return;
		if (now - _lastKeepAliveMs < _keepAliveMs) return;
		_lastKeepAliveMs = now;
		S2S("lobby", "SYS_ROOM_KEEP_ALIVE", new Dictionary<string, object> { { "lobbyId", _lobbyId } }, null);
	}

	// ─────────────────────────────────────────────────────────────────────────
	// Connections
	// ─────────────────────────────────────────────────────────────────────────

	private void AcceptConnections(long now)
	{
		while (_listener.IsConnectionAvailable())
		{
			StreamPeerTcp stream = _listener.TakeConnection();
			var ws = new WebSocketPeer { InboundBufferSize = PeerBufferBytes, OutboundBufferSize = PeerBufferBytes };
			if (ws.AcceptStream(stream) != Error.Ok) continue;
			_peers.Add(new Peer { Ws = ws, OpenedAtMs = now, LastRecvMs = now });
		}
	}

	private void PollPeers(long now)
	{
		foreach (var peer in _peers.ToList())
		{
			peer.Ws.Poll();
			var state = peer.Ws.GetReadyState();

			if (state == WebSocketPeer.State.Open && !peer.Dropped)
			{
				while (peer.Ws.GetAvailablePacketCount() > 0 && !peer.Dropped)
				{
					byte[] packet = peer.Ws.GetPacket();
					peer.LastRecvMs = now;
					try { HandleMessage(peer, packet.GetStringFromUtf8(), now); }
					catch (Exception e) { Drop(peer, $"bad message: {e.Message}"); }
				}
			}

			if (state == WebSocketPeer.State.Closed)
			{
				if (!peer.Dropped) Drop(peer, $"closed ({peer.Ws.GetCloseCode()} {peer.Ws.GetCloseReason()})");
				_peers.Remove(peer);
				continue;
			}

			if (peer.Dropped)
			{
				if (now - peer.DroppedAtMs > CloseGraceMs) _peers.Remove(peer);
			}
			else if (peer.Member == null && !peer.Validating && now - peer.OpenedAtMs > _connectionTimeoutMs)
			{
				Drop(peer, "no connect message");
			}
			else if (peer.Member != null && now - peer.LastRecvMs > _connectionTimeoutMs)
			{
				Drop(peer, "timed out");
			}
		}
	}

	private void Drop(Peer peer, string reason)
	{
		if (peer.Dropped) return;
		peer.Dropped = true;
		peer.DroppedAtMs = NowMs();
		peer.Ws.Close(1000, reason);

		var member = peer.Member;
		peer.Member = null;
		if (member != null) OnMemberDisconnected(member, reason);
		else Log($"Dropped unauthenticated connection: {reason}");
	}

	private void Reject(Peer peer, string reason)
	{
		Log($"Rejected connection: {reason}");
		Send(peer, new Dictionary<string, object> { { "op", "error" }, { "data", new Dictionary<string, object> { { "reason", reason } } } });
		Drop(peer, reason);
	}

	private IEnumerable<Peer> Connected() => _peers.Where(p => !p.Dropped && p.Member != null);

	private void OnMemberDisconnected(LobbyMember member, string reason)
	{
		Log($"{member.Name} ({member.CxId}) disconnected: {reason}");
		if (_phase == Phase.Stopping) return;

		Broadcast(Sys("DISCONNECT", member.CxId), null);

		if (member.CxId == _ownerCxId)
		{
			var next = Connected().FirstOrDefault();
			if (next != null)
			{
				_ownerCxId = next.Member.CxId;
				Broadcast(Sys("MIGRATE_OWNER", _ownerCxId), null);
			}
		}

		// Long-lived lobbies keep a member until the server reports they left.
		if (!_disbandOnStart && _endMatchAtMs == 0)
		{
			var data = new Dictionary<string, object>
			{
				{ "lobbyId", _lobbyId },
				{ "cxId", member.CxId },
				{ "reason", "LOST_CONNECTION" },
				{ "details", reason }
			};
			if (!string.IsNullOrEmpty(_ownerCxId) && _ownerCxId != member.CxId) data["newOwnerCxId"] = _ownerCxId;
			S2S("lobby", "SYS_MEMBER_LEFT", data, null);
		}
	}

	// ─────────────────────────────────────────────────────────────────────────
	// Messages
	// ─────────────────────────────────────────────────────────────────────────

	private void HandleMessage(Peer peer, string text, long now)
	{
		var msg = Parse(text);
		if (msg == null) return;
		string op = Str(msg, "op");
		var data = Obj(msg, "data");

		if (peer.Member == null)
		{
			if (op == "connect" && !peer.Validating) HandleConnect(peer, data);
			else if (!peer.Validating) Reject(peer, "expected connect");
			return;
		}

		var from = peer.Member;
		switch (op)
		{
			case "move":
				if (!TryPoint(data, out float mx, out float my)) return;
				Broadcast(Game("move", from.CxId, new Dictionary<string, object> { { "x", mx }, { "y", my } }), peer);
				break;

			case "shockwave":
				if (!TryPoint(data, out float sx, out float sy)) return;
				float angle = data.ContainsKey("angle") ? ToFloat(data["angle"]) : 0f;
				if (!float.IsFinite(angle)) angle = 0f;

				if (_resultsSentAtMs == 0)
				{
					_splotches.Add(new Splotch { X = sx, Y = sy, Angle = angle, ColorIndex = from.ColorIndex, TimeMs = now, CxId = from.CxId });
				}

				// "to" is the sender's per-player mask; absent means everyone.
				HashSet<string> to = msg.ContainsKey("to") && msg["to"] is IEnumerable list && msg["to"] is not string
					? new HashSet<string>(list.OfType<string>())
					: null;
				var shock = Game("shockwave", from.CxId, new Dictionary<string, object> { { "x", sx }, { "y", sy }, { "angle", angle } });
				foreach (var p in Connected().ToList())
				{
					if (p != peer && (to == null || to.Contains(p.Member.CxId))) Send(p, shock);
				}
				break;

			case "relay_ping":
				int ping = data.ContainsKey("ping") ? Convert.ToInt32(data["ping"]) : -1;
				Broadcast(Game("relay_ping", from.CxId, new Dictionary<string, object> { { "ping", ping } }), peer);
				break;

			case "ping":
				Send(peer, new Dictionary<string, object> { { "op", "pong" }, { "data", data } });
				break;

			case "end_match":
				if (from.CxId == _ownerCxId && _resultsSentAtMs == 0) SendResults(now);
				break;
		}
	}

	private void HandleConnect(Peer peer, Dictionary<string, object> data)
	{
		if (_resultsSentAtMs > 0)
		{
			Reject(peer, "match is ending");
			return;
		}

		string lobbyId = Str(data, "lobbyId");
		string cxId = Str(data, "cxId");
		string passcode = Str(data, "passcode");
		if (lobbyId != _lobbyId || string.IsNullOrEmpty(cxId) || string.IsNullOrEmpty(passcode))
		{
			Reject(peer, "bad connect request");
			return;
		}

		if (_members.TryGetValue(cxId, out var known) && known.Passcode == passcode)
		{
			Accept(peer, known);
			return;
		}

		if (!_allowJoinInProgress)
		{
			Reject(peer, "bad credentials");
			return;
		}

		// Not in the launch roster: ask brainCloud whether they joined since (join in progress).
		peer.Validating = true;
		S2S("lobby", "SYS_GET_LOBBY_MEMBER", new Dictionary<string, object> { { "lobbyId", _lobbyId }, { "cxId", cxId } }, response =>
		{
			peer.Validating = false;
			if (peer.Dropped) return;

			var member = StatusOf(response) == 200 ? ParseMember(Obj(response, "data")) : null;
			if (member == null || member.CxId != cxId || member.Passcode != passcode)
			{
				Reject(peer, "bad credentials");
				return;
			}
			if (_members.TryGetValue(cxId, out var existing)) member.EverConnected = existing.EverConnected;
			_members[cxId] = member;
			Accept(peer, member);
		});
	}

	private void Accept(Peer peer, LobbyMember member)
	{
		// A reconnect replaces the member's old connection without reporting them as gone.
		foreach (var old in _peers.Where(p => p != peer && p.Member == member).ToList())
		{
			old.Member = null;
			Drop(old, "replaced by a new connection");
		}

		long now = NowMs();
		peer.Member = member;
		member.EverConnected = true;
		if (_matchStartMs == 0) _matchStartMs = now;
		Log($"{member.Name} ({member.CxId}) connected");

		Send(peer, new Dictionary<string, object>
		{
			{ "op", "connected" },
			{ "data", new Dictionary<string, object>
				{
					{ "cxId", member.CxId },
					{ "lobbyId", _lobbyId },
					{ "ownerCxId", _ownerCxId },
					{ "round", _round },
					{ "elapsedMs", now - _matchStartMs },
					{ "durationMs", Main.MatchDurationMs }
				}
			}
		});
		SendSplotchSync(peer);
		Broadcast(Sys("CONNECT", member.CxId), peer);
	}

	// Replays the canvas to a (late) joiner. Same "splotch_sync" format as the relay host sends,
	// except the owner travels as a cxId ("oc") since there are no relay netIds here.
	private void SendSplotchSync(Peer peer)
	{
		int i = 0;
		do
		{
			var batch = _splotches.Skip(i).Take(SplotchSyncChunk).Select(s => (object)new Dictionary<string, object>
			{
				{ "x", s.X }, { "y", s.Y }, { "c", s.ColorIndex }, { "a", s.Angle }, { "t", s.TimeMs }, { "oc", s.CxId }
			}).ToArray();

			Send(peer, new Dictionary<string, object>
			{
				{ "op", "splotch_sync" },
				{ "data", new Dictionary<string, object> { { "first", i == 0 }, { "splotches", batch } } }
			});
			i += SplotchSyncChunk;
		} while (i < _splotches.Count);
	}

	// ─────────────────────────────────────────────────────────────────────────
	// Match: duration -> match_result -> END_MATCH -> disconnect -> SYS_ROOM_STOPPED
	// ─────────────────────────────────────────────────────────────────────────

	private void TickMatch(long now)
	{
		if (_matchStartMs == 0) return;

		if (_resultsSentAtMs == 0)
		{
			if (now - _matchStartMs >= Main.MatchDurationMs) SendResults(now);
		}
		else if (_endMatchAtMs == 0)
		{
			if (now - _resultsSentAtMs >= Main.ResultGraceMs)
			{
				_endMatchAtMs = now;
				Log("Ending match");
				Broadcast(Sys("END_MATCH", null), null);
			}
		}
		else if (now - _endMatchAtMs >= _endMatchTimeoutMs)
		{
			Shutdown(0, "match ended");
		}
	}

	private void SendResults(long now)
	{
		_resultsSentAtMs = now;

		var splotches = _splotches.Select(s => new Coverage.SplotchLike(s.X, s.Y, s.ColorIndex, s.CxId)).ToList();
		var members = _members.Values.Where(m => m.EverConnected).Select(m => new Coverage.MemberLike(m.CxId, m.ColorIndex)).ToList();
		var coverage = Coverage.Compute(splotches, members);

		var entries = coverage.Select(c => (object)new Dictionary<string, object>
		{
			{ "cx", c.CxId }, { "r", c.Rank }, { "c", (int)(c.CoveragePct * 100 + 0.5f) }, { "b", c.Beaten }
		}).ToArray();

		Log($"Match results for round {_round}: {entries.Length} player(s), {_splotches.Count} splotch(es)");
		Broadcast(new Dictionary<string, object>
		{
			{ "op", "match_result" },
			{ "data", new Dictionary<string, object> { { "round", _round }, { "first", true }, { "last", true }, { "e", entries } } }
		}, null);
	}

	// Nobody connected and nobody still expected: the room is done.
	private void TickIdle(long now)
	{
		if (!_roomReadySent || _endMatchAtMs > 0) return;
		if (_peers.Any(p => !p.Dropped)) return;

		bool waitingForMembers = now - _readyAtMs < _memberTimeoutMs && _members.Values.Any(m => m.Expected && !m.EverConnected);
		if (!waitingForMembers) Shutdown(0, "no players connected");
	}

	private void Shutdown(int exitCode, string reason)
	{
		if (_phase == Phase.Stopping) return;
		Log($"Shutting down: {reason}");
		_phase = Phase.Stopping;
		_exitCode = exitCode;
		_quitAtMs = NowMs() + ShutdownDeadlineMs;

		foreach (var peer in _peers.ToList()) Drop(peer, reason);
		_listener?.Stop();

		// Hand the lobby back to brainCloud so the next round can launch a new server.
		if (_roomReadySent && !_disbandOnStart)
		{
			_shutdownRequests.Enqueue(Request("lobby", "SYS_ROOM_STOPPED", new Dictionary<string, object> { { "lobbyId", _lobbyId } }));
		}
		if (!string.IsNullOrEmpty(Env("SERVER_ID")))
		{
			_shutdownRequests.Enqueue(Request("roomServer", "SYS_ROOM_SESSION_ENDED", SessionData()));
		}
		SendNextShutdownRequest();
	}

	private void SendNextShutdownRequest()
	{
		if (_shutdownRequests.Count == 0 || _s2s == null)
		{
			// Leave a moment for the close frames to go out.
			_quitAtMs = Math.Min(_quitAtMs, NowMs() + 500);
			return;
		}
		_s2s.Request(_shutdownRequests.Dequeue(), _ => SendNextShutdownRequest());
	}

	private void Quit(int code)
	{
		_phase = Phase.Stopping;
		_quitAtMs = long.MaxValue;
		Log($"Exit {code}");
		GetTree().Quit(code);
	}

	// ─────────────────────────────────────────────────────────────────────────
	// Sending
	// ─────────────────────────────────────────────────────────────────────────

	private static Dictionary<string, object> Game(string op, string fromCxId, Dictionary<string, object> data) =>
		new() { { "op", op }, { "from", fromCxId }, { "data", data } };

	// System messages carry "sys" and mirror the relay's CONNECT/DISCONNECT/MIGRATE_OWNER/END_MATCH.
	private Dictionary<string, object> Sys(string op, string cxId)
	{
		var msg = new Dictionary<string, object> { { "sys", true }, { "op", op }, { "lobbyId", _lobbyId } };
		if (cxId != null) msg["cxId"] = cxId;
		return msg;
	}

	private void Send(Peer peer, Dictionary<string, object> msg)
	{
		if (peer.Dropped || peer.Ws.GetReadyState() != WebSocketPeer.State.Open) return;
		peer.Ws.SendText(JsonWriter.Serialize(msg));
	}

	private void Broadcast(Dictionary<string, object> msg, Peer except)
	{
		string text = JsonWriter.Serialize(msg);
		foreach (var p in Connected().ToList())
		{
			if (p != except && p.Ws.GetReadyState() == WebSocketPeer.State.Open) p.Ws.SendText(text);
		}
	}

	// ─────────────────────────────────────────────────────────────────────────
	// S2S helpers
	// ─────────────────────────────────────────────────────────────────────────

	private static Dictionary<string, object> Request(string service, string operation, Dictionary<string, object> data) =>
		new() { { "service", service }, { "operation", operation }, { "data", data } };

	private void S2S(string service, string operation, Dictionary<string, object> data, Action<Dictionary<string, object>> onResponse)
	{
		_s2s.Request(Request(service, operation, data), responseString =>
		{
			var response = Parse(responseString);
			if (StatusOf(response) != 200) GD.PrintErr($"{operation} failed: {responseString}");
			onResponse?.Invoke(response);
		});
	}

	private static Dictionary<string, object> SessionData() => new()
	{
		{ "serverId", Env("SERVER_ID") },
		{ "serverContext", BrainCloudS2SPrl.ParseServerContext() }
	};

	private static string ResolveS2SUrl()
	{
		string url = Env("S2S_URL");
		if (!string.IsNullOrEmpty(url)) return url;

		string host = Env("SERVER_HOST"), port = Env("SERVER_PORT");
		if (!string.IsNullOrEmpty(host) && !string.IsNullOrEmpty(port)) return $"https://{host}:{port}/s2sdispatcher";
		return DefaultS2SUrl;
	}

	// ─────────────────────────────────────────────────────────────────────────
	// JSON / misc helpers
	// ─────────────────────────────────────────────────────────────────────────

	private static LobbyMember ParseMember(Dictionary<string, object> json)
	{
		string cxId = Str(json, "cxId"), passcode = Str(json, "passcode");
		if (string.IsNullOrEmpty(cxId) || string.IsNullOrEmpty(passcode)) return null;

		var extra = Obj(json, "extra");
		return new LobbyMember
		{
			CxId = cxId,
			Passcode = passcode,
			Name = Str(json, "name"),
			ColorIndex = extra.ContainsKey("colorIndex") ? Convert.ToInt32(extra["colorIndex"]) : 0
		};
	}

	private static bool TryPoint(Dictionary<string, object> data, out float x, out float y)
	{
		x = y = 0;
		if (!data.ContainsKey("x") || !data.ContainsKey("y")) return false;
		x = ToFloat(data["x"]);
		y = ToFloat(data["y"]);
		if (!float.IsFinite(x) || !float.IsFinite(y)) return false;
		x = Math.Clamp(x, 0f, 1f);
		y = Math.Clamp(y, 0f, 1f);
		return true;
	}

	private static float ToFloat(object o)
	{
		try { return Convert.ToSingle(o); } catch { return float.NaN; }
	}

	private static Dictionary<string, object> Parse(string json)
	{
		try { return JsonReader.Deserialize(json) as Dictionary<string, object>; }
		catch { return null; }
	}

	private static int StatusOf(Dictionary<string, object> response) =>
		response != null && response.ContainsKey("status") ? Convert.ToInt32(response["status"]) : 0;

	private static Dictionary<string, object> Obj(Dictionary<string, object> d, string key) =>
		d != null && d.TryGetValue(key, out var v) && v is Dictionary<string, object> o ? o : new Dictionary<string, object>();

	private static IEnumerable<Dictionary<string, object>> Objs(object value) =>
		value is IEnumerable list && value is not string ? list.OfType<Dictionary<string, object>>() : Enumerable.Empty<Dictionary<string, object>>();

	private static string Str(Dictionary<string, object> d, string key) =>
		d != null && d.TryGetValue(key, out var v) ? v as string ?? "" : "";

	private static bool Bool(Dictionary<string, object> d, string key) =>
		d.TryGetValue(key, out var v) && v is bool b && b;

	private static string Env(string name) => System.Environment.GetEnvironmentVariable(name) ?? "";

	private static int EnvInt(string name, int fallback) => int.TryParse(Env(name), out int v) ? v : fallback;

	private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

	private static void Log(string msg) => GD.Print($"[RoomServer] {msg}");
}
