#!/usr/bin/env python3
"""Builds src/AVAFHIRExplorer.Core/Definitions/r4.json.gz from the official FHIR R4 definitions.

The FHIR specification is published by HL7 under CC0 ("no rights reserved"). Download its definitions once:

    curl -LO https://hl7.org/fhir/R4/definitions.json.zip && unzip definitions.json.zip -d defs
    python3 tools/make_definitions.py defs

What it keeps, for every resource and data type of R4 (4.0.1):
  - each element's path, cardinality (min, max), types (with a reference's target resources), short description,
    and the value set it is bound to when the binding is required;
  - the codes of every required value set the definitions can list (from the value set's own concepts, or the whole
    code systems it includes);
  - the invariants each resource and data type declares itself (key, severity, the rule in words, and its FHIRPath);
  - every search parameter: its name, type, FHIRPath expression and, for references, the target types.
"""
import gzip
import json
import os
import sys


def load(folder, name):
    with open(os.path.join(folder, name), encoding="utf-8") as f:
        return json.load(f)


def entries(bundle):
    for e in bundle.get("entry", []):
        r = e.get("resource")
        if r:
            yield r


def rules_of(el, name):
    """The invariants an element declares (not the ones every element inherits, which the checks cover anyway)."""
    return [[c["key"], c.get("severity", "error"), c.get("human", ""), c["expression"]]
            for c in el.get("constraint", [])
            if c.get("expression") and c.get("source", "").rsplit("/", 1)[-1] in (name, "")
            and not c["key"].startswith("ele-") and c["key"] not in ("dom-6",)]


def main():
    folder = sys.argv[1] if len(sys.argv) > 1 else "defs"
    out = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "src", "AVAFHIRExplorer.Core", "Definitions", "r4.json.gz")

    types = {}
    required = set()
    for fname in ("profiles-types.json", "profiles-resources.json"):
        for sd in entries(load(folder, fname)):
            if sd.get("resourceType") != "StructureDefinition" or sd.get("derivation") == "constraint":
                continue
            if sd.get("kind") not in ("primitive-type", "complex-type", "resource"):
                continue
            name = sd["id"]
            elements = []
            root_rules = []
            for el in sd.get("snapshot", {}).get("element", []):
                path = el["path"]
                if path == name:
                    root_rules = rules_of(el, name)
                    continue
                tl = []
                for t in el.get("type", []):
                    code = t.get("code", "")
                    if code.startswith("http://hl7.org/fhirpath/System."):
                        code = "System." + code.rsplit(".", 1)[1]
                    targets = [p.rsplit("/", 1)[1] for p in t.get("targetProfile", [])]
                    tl.append(code + ("(" + "|".join(targets) + ")" if targets and code in ("Reference", "canonical") else ""))
                if "contentReference" in el:
                    tl = ["@" + el["contentReference"].lstrip("#")]
                binding = None
                b = el.get("binding")
                if b and b.get("strength") == "required" and b.get("valueSet"):
                    binding = b["valueSet"].split("|")[0]
                    required.add(binding)
                row = [path, el.get("min", 0), el.get("max", "*"), tl, el.get("short", ""), binding]
                rules = rules_of(el, name)
                if rules:
                    row.append(rules)
                elements.append(row)
            types[name] = {
                "kind": sd["kind"],
                "base": (sd.get("baseDefinition") or "").rsplit("/", 1)[-1] or None,
                "abstract": sd.get("abstract", False),
                "short": (sd.get("description") or "").split("\n")[0][:300],
                "elements": elements,
                "rules": root_rules,
            }

    # Code systems and value sets, to list the codes of the required bindings.
    systems = {}
    valuesets = {}
    for fname in ("valuesets.json", "v3-codesystems.json", "v2-tables.json"):
        path = os.path.join(folder, fname)
        if not os.path.exists(path):
            continue
        for r in entries(load(folder, fname)):
            if r.get("resourceType") == "CodeSystem" and r.get("url"):
                codes = []

                def walk(concepts):
                    for c in concepts or []:
                        codes.append([c.get("code"), c.get("display") or ""])
                        walk(c.get("concept"))
                walk(r.get("concept"))
                systems[r["url"]] = codes
            elif r.get("resourceType") == "ValueSet" and r.get("url"):
                valuesets[r["url"]] = r
    expanded = {}
    for url in sorted(required):
        vs = valuesets.get(url)
        if not vs:
            continue
        codes = []
        ok = True
        for inc in vs.get("compose", {}).get("include", []):
            system = inc.get("system")
            if inc.get("filter") or inc.get("valueSet"):
                ok = False
                break
            if inc.get("concept"):
                codes += [[c["code"], c.get("display") or "", system] for c in inc["concept"]]
            elif system in systems:
                codes += [[c, d, system] for c, d in systems[system]]
            else:
                ok = False
                break
        if ok and codes and len(codes) <= 2000:
            expanded[url] = codes

    search = {}
    for sp in entries(load(folder, "search-parameters.json")):
        if sp.get("resourceType") != "SearchParameter":
            continue
        for base in sp.get("base", []):
            search.setdefault(base, []).append([sp["code"], sp["type"], sp.get("expression") or "", sp.get("target", [])])

    data = {"version": "4.0.1", "types": types, "valuesets": expanded, "search": search}
    os.makedirs(os.path.dirname(out), exist_ok=True)
    with gzip.open(out, "wt", encoding="utf-8", compresslevel=9) as f:
        json.dump(data, f, separators=(",", ":"))
    print(f"{len(types)} types ({sum(1 for t in types.values() if t['kind'] == 'resource')} resources), "
          f"{sum(len(t['elements']) for t in types.values())} elements, {len(expanded)} of {len(required)} required value sets, "
          f"{sum(len(v) for v in search.values())} search parameters -> {os.path.getsize(out) // 1024} KB")


if __name__ == "__main__":
    main()
