"""One console logger for the viewer (a module of its own so every other module can use it)."""


def log(msg):
    print(f"[viewer] {msg}", flush=True)
