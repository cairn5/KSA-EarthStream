"""Where the data lives: the folder in EARTHSTREAM_DATA, or D:/KSAData. Every tool's default input and output is under it."""
import hashlib
import os
from pathlib import Path

DATA = Path(os.environ.get("EARTHSTREAM_DATA") or "D:/KSAData")


# A prepared set lives in prepared/v<n>/<key> beside its manifest.json. The key is the first 16 hex digits of the
# manifest's upper-case SHA-256: the full 64 put the deepest texture paths over Windows' 260-character limit on
# installs with long mod folders. The mod still reads folders named by the full hash
# (src/EarthStream.Core/Buildings/PreparedFolder.cs).
PREPARED_KEY = 16


def prepared_key(manifest_bytes):
    return hashlib.sha256(manifest_bytes).hexdigest().upper()[:PREPARED_KEY]
