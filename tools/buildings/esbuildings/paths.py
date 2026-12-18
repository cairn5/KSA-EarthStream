"""Where the data lives: the folder in EARTHSTREAM_DATA, or D:/KSAData. Every tool's default input and output is under it."""
import os
from pathlib import Path

DATA = Path(os.environ.get("EARTHSTREAM_DATA") or "D:/KSAData")
