"""S-28..39. Use both signed M4 fixtures, real owner decisions and the live Host WebSocket."""
import json
import re
import secrets

from pipe_parity import require

INTERFACE = "dev.longe.wired.notes.lines@1"


def exercise_wiring(root, port, headers, session, http, exchange):
    def api(path, body=None):
        verb = "GET" if body is None else "POST"
        raw = None if body is None else json.dumps(body).encode("utf-8")
        status, _, reply = http(port, verb, "/api/" + path, headers, raw)
        require(status == 200, f"wiring {verb} {path.split('/')[0]} returned {status}")
        return json.loads(reply)

    def install(sample):
        # The development packer creates only a disposable profile key.
        signed = api("developer/pack", {"folder": str(root / "tests/applications" / sample)})
        package = signed["package"]
        preview = api("preview", package)
        key = preview["key"]
        require(signed["preview"]["key"] == key and preview["action"] == "install", "preview")
        change = {k: preview[k] for k in ("action", "generation", "revision", "digest")}
        decision = dict(key=key, package=package, seal=preview["seal"],
                        change=dict(change, requestId=secrets.token_hex(16)))
        if change["digest"] is not None:
            trial = api("trial", decision)
            # The probe stands in for the trial page. The browser suite runs its actual HTML.
            decision["trial"] = dict(stamp=trial["stamp"], ready=True)
        receipt = api("actions", decision)
        require(receipt["phase"] == "applied" and receipt["action"] == "install", "install")
        return key

    user, provider = install("wired-tasks"), install("wired-notes")
    require(user != provider, "distinct applications")
    state = {app["key"]: app["installation"] for app in api("state")["applications"]}
    change = dict(user=user, provider=provider, interface=INTERFACE,
                  userRevision=state[user]["revision"], providerRevision=state[provider]["revision"])
    api("wiring/confirm", change)

    def page(name, key):
        lease = api("open/" + key)
        require(lease["wired"] is True, "wired lease")
        return dict(op="attend", page=name, key=key, token=lease["token"], generation=lease["generation"])

    tasks, notes = page("tasks", user), page("notes", provider)
    query, reply = {"query": "同一条"}, {"lines": ["同一条合成记录"]}
    transcript = []

    def peer(send, receive):
        def read(kind, name, number=None, error=None):
            frame = receive()
            require(isinstance(frame, dict) and frame["kind"] == kind and frame["page"] == name
                    and frame.get("error") == error, "wiring frame kind, recipient or error")
            if number is not None:
                require(frame["id"] == number, "correlate caller request")
            transcript.append([kind, name, sorted(frame), number, error])
            return frame

        def call(number):
            send(dict(op="call", page="tasks", id=number, interface=INTERFACE,
                      operation="find", input=json.dumps(query)))

        def routed(number):
            call(number)
            frame = read("call", "notes")
            require(frame["interface"] == INTERFACE and frame["operation"] == "find"
                    and json.loads(frame["input"]) == query and type(frame["id"]) is int, "forwarded call")
            return dict(op="answer", page="notes", id=frame["id"], output=json.dumps(reply))

        for app in (tasks, notes):
            send(app)
            send(dict(op="ready", page=app["page"]))
        send(dict(op="connections", page="tasks", id=20, interface=INTERFACE))
        connections = json.loads(read("result", "tasks", 20)["output"])
        require(isinstance(connections, list) and len(connections) == 1
                and connections[0]["usable"] is True and re.fullmatch("[a-f0-9]{32}", connections[0]["connection"]),
                "exactly one usable connection")
        send(routed(21))
        require(json.loads(read("result", "tasks", 21)["output"]) == reply, "two-way reply")

        late = routed(22)
        api("wiring/revoke", change)
        read("result", "tasks", 22, "WIRING_ENDED")
        send(late)
        call(23)
        read("result", "tasks", 23, "WIRING_MISSING")

        # Ordered frames on this same socket must not resurrect a departed page or a late result.
        send(dict(op="leave", page="tasks"))
        call(24)
        read("result", "tasks", 24, "DENIED")
        send(dict(op="leave", page="notes"))

    status, initial = exchange(port, headers["Origin"], [{"op": "hello", "session": session}], peer=peer)
    require(status == 101 and len(initial) == 1 and initial[0]["kind"] == "hello"
            and len(transcript) == 7, "full live WebSocket transcript")
    return transcript
