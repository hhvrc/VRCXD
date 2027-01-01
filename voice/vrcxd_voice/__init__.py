"""VRCXD's voice worker: one short recording and a list of commands in, the matching command's id out."""

import os

# ONNX Runtime, which runs the speech detection, reports its use to Microsoft unless this is set
# before it is imported, and the model hub's client counts downloads. Nothing here phones home.
os.environ["ORT_DISABLE_TELEMETRY"] = "1"
os.environ["HF_HUB_DISABLE_TELEMETRY"] = "1"
