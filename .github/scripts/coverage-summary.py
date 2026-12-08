import glob
import sys
import xml.etree.ElementTree as ET

files = glob.glob(sys.argv[1] if len(sys.argv) > 1 else "**/coverage.cobertura.xml", recursive=True)
if not files:
    sys.exit("no coverage.cobertura.xml found")
root = ET.parse(files[0]).getroot()

modules = {}
for cls in root.iter("class"):
    parts = cls.get("filename", "").replace("\\", "/").split("/")
    key = "/".join(parts[:2]) if parts[0] == "Modules" and len(parts) > 2 else parts[0]
    lines = cls.find("lines")
    for line in ([] if lines is None else lines.iter("line")):
        covered, total = modules.get(key, (0, 0))
        modules[key] = (covered + (int(line.get("hits", "0")) > 0), total + 1)

def pct(c, t):
    return f"{100 * c / t:.1f}%" if t else "n/a"

total_c = sum(c for c, _ in modules.values())
total_t = sum(t for _, t in modules.values())
print("### Test coverage\n")
print(f"**Line coverage: {pct(total_c, total_t)}** ({total_c}/{total_t} lines)\n")
print("| Area | Lines | Coverage |")
print("|---|---|---|")
for key, (c, t) in sorted(modules.items()):
    print(f"| `{key}` | {c}/{t} | {pct(c, t)} |")
