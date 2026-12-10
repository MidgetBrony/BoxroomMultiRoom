#!/usr/bin/env python3
"""Prepare the attributed elevator landing GLB without touching the original."""
import json, struct, sys
from pathlib import Path

src, dest = map(Path, sys.argv[1:])
data = src.read_bytes()
magic, version, size, length, kind = struct.unpack_from("<4s4I", data)
assert (magic, version, size, kind) == (b"glTF", 2, len(data), 0x4E4F534A)
model = json.loads(data[20:20+length])
assert not any("uri" in entry for key in ("buffers", "images") for entry in model[key])
names = ("LeftOutsideDoor", "RightOutsideDoor", "ElevatorOutsideArmature", "ElevatorCallingButtons")
roots = [i for i, n in enumerate(model["nodes"]) if n["name"] in names]
assert len(roots) == 4
model["scenes"][model["scene"]]["nodes"] = roots
animation, = model["animations"]
channels = [c for c in animation["channels"] if c["target"]["node"] in roots]
assert len(channels) == 2 and all(c["target"]["path"] == "translation" for c in channels)
samplers = []
for channel in channels:
    samplers.append(animation["samplers"][channel["sampler"]])
    channel["sampler"] = len(samplers) - 1
animation.update(channels=channels, samplers=samplers)
# Compact the scene's node table, and fix animation targets to match.
for channel in channels:
    channel["target"]["node"] = roots.index(channel["target"]["node"])
model["nodes"] = [model["nodes"][i] for i in roots]
model["scenes"] = [{"nodes": list(range(len(roots)))}]
model["scene"] = 0
model["asset"]["extras"] = {"credit":"Simple Elevator with Animation by lhaegy.fu (CC BY 4.0); cropped and adapted by MultiRoom."}
# This used to inherit glTF's default 100% metallic response. Use a satin
# surface that still shows under diffuse light without reflection probes.
metal, = [m for m in model["materials"] if m.get("name") == "Metal"]
surface = metal["pbrMetallicRoughness"]
surface.pop("metallicRoughnessTexture", None)
surface.update(baseColorFactor=[.56, .59, .60, 1], metallicFactor=.12, roughnessFactor=.46)
metal["emissiveFactor"] = [.024, .027, .029]
indicator, = [m for m in model["materials"] if m.get("name") == "Emission"]
indicator["emissiveFactor"] = [.85, .49, .095]
js = json.dumps(model, separators=(",", ":")).encode()
js += b" " * (-len(js) % 4)
tail = data[20+length:]
dest.parent.mkdir(parents=True, exist_ok=True)
dest.write_bytes(struct.pack("<4s4I", magic, version, 20+len(js)+len(tail), len(js), kind) + js + tail)
print(dest, len(dest.read_bytes()), "bytes; 4 visible nodes, 2 animated doors")
