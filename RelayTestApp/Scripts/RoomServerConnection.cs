using BrainCloud.JsonFx.Json;
using Godot;
using System;
using System.Collections.Generic;

/// <summary>
/// Client side of the custom room server (Server/RoomServer.cs): a WebSocket that authenticates
/// with the lobby passcode from ROOM_READY, then exchanges JSON messages. Poll() every frame.
/// </summary>
public class RoomServerConnection
{
	private const long ConnectTimeoutMs = 10000;
	private const int BufferBytes = 1 << 20;

	public event Action<Dictionary<string, object>> Connected;
	public event Action<Dictionary<string, object>> MessageReceived;
	public event Action<string> Closed;

	public bool IsConnected { get; private set; }
	public int LastPingMs { get; private set; } = -1;

	private WebSocketPeer _ws;
	private string _connectJson;
	private bool _sentConnect;
	private bool _closed;
	private long _startedAtMs;

	public void Connect(string host, int port, string passcode, string lobbyId, string cxId)
	{
		_connectJson = JsonWriter.Serialize(new Dictionary<string, object>
		{
			{ "op", "connect" },
			{ "data", new Dictionary<string, object> { { "lobbyId", lobbyId }, { "cxId", cxId }, { "passcode", passcode } } }
		});

		string url = host.Contains("://") ? host : $"wss://{host}:{port}";
		GD.Print($"Connecting to room server at {url}");

		_startedAtMs = NowMs();
		_ws = new WebSocketPeer { InboundBufferSize = BufferBytes, OutboundBufferSize = BufferBytes };
		Error err = _ws.ConnectToUrl(url);
		if (err != Error.Ok) Fail($"connect error {err}");
	}

	public void Poll()
	{
		if (_ws == null || _closed) return;

		_ws.Poll();
		var state = _ws.GetReadyState();

		if (state == WebSocketPeer.State.Open)
		{
			if (!_sentConnect)
			{
				_sentConnect = true;
				_ws.SendText(_connectJson);
			}

			while (!_closed && _ws.GetAvailablePacketCount() > 0)
			{
				string text = _ws.GetPacket().GetStringFromUtf8();
				Dictionary<string, object> msg;
				try { msg = JsonReader.Deserialize(text) as Dictionary<string, object>; }
				catch { continue; }
				if (msg != null) Handle(msg);
			}
		}
		else if (state == WebSocketPeer.State.Closed)
		{
			Fail($"closed ({_ws.GetCloseCode()} {_ws.GetCloseReason()})");
		}
		else if (!IsConnected && NowMs() - _startedAtMs > ConnectTimeoutMs)
		{
			Fail("timed out connecting");
		}
	}

	private void Handle(Dictionary<string, object> msg)
	{
		string op = msg.TryGetValue("op", out var o) ? o as string : "";
		var data = msg.TryGetValue("data", out var d) ? d as Dictionary<string, object> : null;

		switch (op)
		{
			case "connected":
				IsConnected = true;
				Connected?.Invoke(data ?? new Dictionary<string, object>());
				break;
			case "pong":
				if (data != null && data.TryGetValue("t", out var t)) LastPingMs = (int)(NowMs() - Convert.ToInt64(t));
				break;
			case "error":
				string reason = data != null && data.TryGetValue("reason", out var r) ? r as string : "error";
				Fail($"rejected: {reason}");
				break;
			default:
				MessageReceived?.Invoke(msg);
				break;
		}
	}

	public void Send(string op, Dictionary<string, object> data, IEnumerable<string> to = null)
	{
		if (!IsConnected || _closed) return;
		var msg = new Dictionary<string, object> { { "op", op }, { "data", data ?? new Dictionary<string, object>() } };
		if (to != null) msg["to"] = new List<string>(to).ToArray();
		_ws.SendText(JsonWriter.Serialize(msg));
	}

	// The reply ("pong") updates LastPingMs.
	public void SendPing() => Send("ping", new Dictionary<string, object> { { "t", NowMs() } });

	/// <summary>Close without raising Closed (we chose to leave).</summary>
	public void Close()
	{
		if (_closed) return;
		_closed = true;
		IsConnected = false;
		CloseSocket();
	}

	private void Fail(string reason)
	{
		if (_closed) return;
		_closed = true;
		IsConnected = false;
		CloseSocket();
		GD.Print($"Room server connection ended: {reason}");
		Closed?.Invoke(reason);
	}

	// Nothing polls us after this, so flush the close frame now.
	private void CloseSocket()
	{
		if (_ws == null) return;
		_ws.Close();
		_ws.Poll();
	}

	private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}
