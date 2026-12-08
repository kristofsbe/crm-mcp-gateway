"""Adds the values crm-mcp-gateway needs to the org's Case Status and Case Type value sets, keeping all others."""
import pathlib
import sys
import xml.etree.ElementTree as ET

NS = "http://soap.sforce.com/2006/04/metadata"
ET.register_namespace("", NS)
NEEDED = {
    "CaseStatus": [("On Hold", {"closed": "false"})],
    "CaseType": [(v, {}) for v in ["Breakdown", "Maintenance", "Installation", "Warranty", "Billing question"]],
}

source, target = pathlib.Path(sys.argv[1]), pathlib.Path(sys.argv[2])
target.mkdir(parents=True, exist_ok=True)
for name, values in NEEDED.items():
    found = list(source.rglob(f"{name}.standardValueSet-meta.xml"))
    if not found:
        sys.exit(f"{name} was not retrieved.")
    tree = ET.parse(found[0])
    root = tree.getroot()
    existing = {e.findtext(f"{{{NS}}}fullName") for e in root.findall(f"{{{NS}}}standardValue")}
    added = []
    for value, extra in values:
        if value in existing:
            continue
        el = ET.SubElement(root, f"{{{NS}}}standardValue")
        for tag, text in [("fullName", value), ("default", "false"), ("label", value), *extra.items()]:
            ET.SubElement(el, f"{{{NS}}}{tag}").text = text
        added.append(value)
    tree.write(target / f"{name}.standardValueSet-meta.xml", xml_declaration=True, encoding="UTF-8")
    print(f"{name}: {'added ' + ', '.join(added) if added else 'nothing to add'}")
