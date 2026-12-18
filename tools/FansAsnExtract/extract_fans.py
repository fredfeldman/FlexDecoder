"""Builds fans-cpdlc.json, the FANS-1/A CPDLC (RTCA DO-258 / ARINC 622) PER schema used by
FlexDecoder.Modes.Acars, from libacars' asn1c-generated C sources and its message-text templates.

libacars (https://github.com/szpajder/libacars) is MIT licensed, Copyright (c) 2018-2026
Tomasz Lemiech. Only the grammar facts (types, members, constraints, enumeration names) and
the standard message texts are taken from it.

usage: python extract_fans.py <libacars checkout or folder with asn1/*.c and asn1-format-cpdlc-text.c> <out.json>
"""
import json, os, re, sys

src, out = sys.argv[1], sys.argv[2]
asn1 = os.path.join(src, "asn1") if os.path.isdir(os.path.join(src, "asn1")) else src
files = sorted(f for f in os.listdir(asn1) if f.startswith("FANS") and f.endswith(".c"))

CONSTR = re.compile(r"static asn_per_constraints_t (\w+) GCC_NOTUSED = \{\s*"
                    r"\{ ([A-Z_| ]+),\s*(-?\d+),\s*(-?\d+),\s*(-?\d+),\s*(-?\d+) \}[^\n]*\n\s*"
                    r"\{ ([A-Z_| ]+),\s*(-?\d+),\s*(-?\d+),\s*(-?\d+),\s*(-?\d+) \}[^\n]*\n\s*(\w+),[^\n]*\n?\s*(\w+)", re.S)
MEMBERS = re.compile(r"static asn_TYPE_member_t (\w+)\[\] = \{(.*?)\n\};", re.S)
MEMBER = re.compile(r"\{ (ATF_\w+), (\d+), .*?&asn_DEF_(\w+),\s*(\w+),[^\n]*\n\s*(&?\w+),[^\n]*\n\s*0,\s*\n\s*\"([\w-]*)\"", re.S)
DESC = re.compile(r"asn_TYPE_descriptor_t asn_DEF_(\w+) = \{(.*?)\n\};", re.S)
INHERIT = re.compile(r"static void\s+(\w+)_\d+_inherit_TYPE_descriptor\(asn_TYPE_descriptor_t \*td\) \{.*?asn_DEF_(\w+)\.free_struct", re.S)
OMS = re.compile(r"static const int (\w+)\[\] = \{ ([\d, ]+) \};")
SPC = re.compile(r"static asn_SEQUENCE_specifics_t (\w+) = \{(.*?)\n\};", re.S)
V2E = re.compile(r"static const asn_INTEGER_enum_map_t asn_MAP_(\w+)_value2enum_\d+\[\] = \{(.*?)\n\};", re.S)
ALPHA = re.compile(r"static const int permitted_alphabet_code2value_\d+\[\d+\] = \{(.*?)\};", re.S)

types = {}
anon = 0

def constraint(c):
    if c is None:
        return None
    return {"value": {"flags": c[0], "bits": c[1], "lb": c[3], "ub": c[4]},
            "size": {"flags": c[5], "bits": c[6], "lb": c[8], "ub": c[9]}, "map": c[10] != "0"}

for f in files:
    text = open(os.path.join(asn1, f), encoding="utf-8").read()
    constrs = {m.group(1): (m.group(2).strip(), int(m.group(3)), int(m.group(4)), int(m.group(5)), int(m.group(6)),
                            m.group(7).strip(), int(m.group(8)), int(m.group(9)), int(m.group(10)), int(m.group(11)), m.group(12))
               for m in CONSTR.finditer(text)}
    members = {}
    for m in MEMBERS.finditer(text):
        lst = []
        for e in MEMBER.finditer(m.group(2)):
            lst.append({"flags": e.group(1), "type": e.group(3), "per": e.group(5).lstrip("&") if e.group(5) != "0" else None,
                        "name": e.group(6)})
        expected = m.group(2).count("{ ATF_")
        if len(lst) != expected:
            raise SystemExit(f"{f}: parsed {len(lst)} of {expected} members of {m.group(1)}")
        members[m.group(1)] = lst
    oms = {m.group(1): [int(x) for x in m.group(2).split(",") if x.strip()] for m in OMS.finditer(text)}
    spcs = {}
    for m in SPC.finditer(text):
        om = re.search(r"(asn_MAP_\w+_oms_\d+),\s*/\* Optional members \*/", m.group(2))
        spcs[m.group(1)] = oms.get(om.group(1), []) if om else []
    inherit = {m.group(1): m.group(2) for m in INHERIT.finditer(text)}
    enums = {}
    for m in V2E.finditer(text):
        enums[m.group(1)] = {int(v): n for v, n in re.findall(r"\{ (\d+),\s*\d+,\s*\"(\w+)\" \}", m.group(2))}
    alpha = ALPHA.search(text)
    alphabet = [int(x) for x in re.findall(r"\d+", alpha.group(1))] if alpha else None

    for d in DESC.finditer(text):
        name, body = d.group(1), d.group(2)
        decoder = re.search(r"\b(\w+)_decode_uper,", body).group(1)
        per = re.search(r"&(asn_PER_type_\w+)", body)
        mbr = re.search(r"\b(asn_MBR_\w+),\s*\n?\s*(\d+),", body)
        spc = re.search(r"&(asn_SPC_\w+)", body)
        t = {"per": constraint(constrs.get(per.group(1))) if per else None}
        base = inherit.get(name) if decoder == name else None
        kind = {"CHOICE": "choice", "SEQUENCE": "sequence", "SEQUENCE_OF": "sequenceOf", "NativeInteger": "integer",
                "NativeEnumerated": "enumerated", "IA5String": "ia5", "NumericString": "numeric", "BOOLEAN": "boolean",
                "NULL": "null"}.get(base or decoder)
        if kind is None:
            t["kind"] = "alias"
            t["base"] = base
        else:
            t["kind"] = kind
        if name in enums:
            t["enum"] = enums[name]
        if alphabet and kind in ("numeric", "ia5"):
            t["alphabet"] = alphabet
        if mbr:
            if len(members[mbr.group(1)]) != int(mbr.group(2)):
                raise SystemExit(f"{f}: {name} has {mbr.group(2)} members, parsed {len(members[mbr.group(1)])}")
            optional = set(spcs.get(spc.group(1), [])) if spc else set()
            lst = []
            for i, m in enumerate(members[mbr.group(1)]):
                mt = m["type"]
                if m["per"]:
                    # Inline constrained primitive (or constrained reference): an anonymous type.
                    anon += 1
                    an = f"{name}.{m['name']}"
                    types[an] = {"kind": "alias", "base": mt, "per": constraint(constrs[m["per"]])}
                    mt = an
                lst.append({"name": m["name"], "type": mt, "optional": i in optional})
            t["members"] = lst
        types[name] = t

# Resolve primitive aliases (asn_DEF_NativeInteger etc. used directly as member types).
prims = {"NativeInteger": "integer", "NativeEnumerated": "enumerated", "IA5String": "ia5", "NumericString": "numeric",
         "BOOLEAN": "boolean", "NULL": "null"}
for p, k in prims.items():
    types.setdefault(p, {"kind": k, "per": None})

templates = {}
fmt = os.path.join(src, "asn1-format-cpdlc-text.c")
if not os.path.exists(fmt):
    fmt = os.path.join(os.path.dirname(asn1), "src", "asn1-format-cpdlc-text.c")
for m in re.finditer(r"\{ FANSATC(Uplink|Downlink)MsgElementId_PR_(\w+), \"([^\"]*)\" \}", open(fmt, encoding="utf-8").read()):
    templates[m.group(2)] = m.group(3)

formats = {}
for m in re.finditer(r"\{ \.type = &asn_DEF_(\w+), \.format = (\w+), \.label = (NULL|\"[^\"]*\") \}", open(fmt, encoding="utf-8").read()):
    formats[m.group(1)] = {"format": m.group(2).replace("la_asn1_format_", "").replace("_as_text", ""),
                           "label": None if m.group(3) == "NULL" else m.group(3).strip('"')}

json.dump({"source": "libacars (MIT, Copyright (c) 2018-2026 Tomasz Lemiech), asn1c 0.9.28 output",
           "types": types, "templates": templates, "formats": formats}, open(out, "w", encoding="utf-8"), indent=1, sort_keys=True)
print(f"{len(types)} types, {len(templates)} templates")
