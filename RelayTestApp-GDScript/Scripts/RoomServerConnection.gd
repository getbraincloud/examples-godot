# Copyright 2026 bitHeads, Inc. All Rights Reserved.
# Client side of the CursorParty custom room server: a WebSocket that authenticates with the
# lobby passcode from ROOM_READY, then exchanges JSON messages. Call poll() every frame.
class_name RoomServerConnection
extends RefCounted

signal connected(data: Dictionary)
signal message_received(msg: Dictionary)
signal closed(reason: String)

const _CONNECT_TIMEOUT_MS := 10000
const _BUFFER_BYTES := 1 << 20

var is_open: bool = false
var last_ping_ms: int = -1

var _ws: WebSocketPeer = null
var _connect_json: String = ""
var _sent_connect: bool = false
var _closed: bool = false
var _started_at_ms: int = 0

func connect_to_server(url: String, passcode: String, lobby_id: String, cx_id: String) -> void:
	_connect_json = JSON.stringify({
		"op": "connect",
		"data": {"lobbyId": lobby_id, "cxId": cx_id, "passcode": passcode},
	})
	print("[RoomServer] connecting to ", url)

	_started_at_ms = Time.get_ticks_msec()
	_ws = WebSocketPeer.new()
	_ws.inbound_buffer_size = _BUFFER_BYTES
	_ws.outbound_buffer_size = _BUFFER_BYTES
	var err := _ws.connect_to_url(url)
	if err != OK:
		_fail("connect error %d" % err)

func poll() -> void:
	if _ws == null or _closed:
		return

	_ws.poll()
	var state := _ws.get_ready_state()

	if state == WebSocketPeer.STATE_OPEN:
		if not _sent_connect:
			_sent_connect = true
			_ws.send_text(_connect_json)
		while not _closed and _ws.get_available_packet_count() > 0:
			var msg = JSON.parse_string(_ws.get_packet().get_string_from_utf8())
			if msg is Dictionary:
				_handle(msg)
	elif state == WebSocketPeer.STATE_CLOSED:
		_fail("closed (%d %s)" % [_ws.get_close_code(), _ws.get_close_reason()])
	elif not is_open and Time.get_ticks_msec() - _started_at_ms > _CONNECT_TIMEOUT_MS:
		_fail("timed out connecting")

func _handle(msg: Dictionary) -> void:
	var data: Dictionary = msg.get("data", {}) if msg.get("data") is Dictionary else {}
	match msg.get("op", ""):
		"connected":
			is_open = true
			connected.emit(data)
		"pong":
			if data.has("t"):
				last_ping_ms = int(Time.get_unix_time_from_system() * 1000.0) - int(data["t"])
		"error":
			_fail("rejected: %s" % data.get("reason", "error"))
		_:
			message_received.emit(msg)

# to: Array of cxIds to deliver to, or null for everyone.
func send(op: String, data: Dictionary, to: Variant = null) -> void:
	if not is_open or _closed:
		return
	var msg := {"op": op, "data": data}
	if to != null:
		msg["to"] = to
	_ws.send_text(JSON.stringify(msg))

# The reply ("pong") updates last_ping_ms.
func send_ping() -> void:
	send("ping", {"t": int(Time.get_unix_time_from_system() * 1000.0)})

# Close without emitting closed (we chose to leave).
func close() -> void:
	if _closed:
		return
	_closed = true
	is_open = false
	_close_socket()

func _fail(reason: String) -> void:
	if _closed:
		return
	_closed = true
	is_open = false
	_close_socket()
	print("[RoomServer] connection ended: ", reason)
	closed.emit(reason)

# Nothing polls us after this, so flush the close frame now.
func _close_socket() -> void:
	if _ws == null:
		return
	_ws.close()
	_ws.poll()
