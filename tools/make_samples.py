#!/usr/bin/env python3
"""Writes the made-up FHIR R4 samples in ../samples that aren't hand-written.

Every patient, identifier, address and phone number here is invented. The codes are real (LOINC, SNOMED CT, RxNorm,
CVX), so the chart and searches behave as they would on real data. Run from anywhere:
    python3 tools/make_samples.py
"""
import json
import os
import random

OUT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "samples")
rng = random.Random(1967)

LOINC = "http://loinc.org"
SCT = "http://snomed.info/sct"
RXNORM = "http://www.nlm.nih.gov/research/umls/rxnorm"
UCUM = "http://unitsofmeasure.org"
OBS_CAT = "http://terminology.hl7.org/CodeSystem/observation-category"
INTERP = "http://terminology.hl7.org/CodeSystem/v3-ObservationInterpretation"


def cc(system, code, display):
    return {"coding": [{"system": system, "code": code, "display": display}], "text": display}


def ref(r):
    return {"reference": f"{r['resourceType']}/{r['id']}"}


def quantity(value, unit, code):
    return {"value": value, "unit": unit, "system": UCUM, "code": code}


def patient():
    return {
        "resourceType": "Patient", "id": "pat-771030",
        "meta": {"lastUpdated": "2026-11-02T09:14:00Z"},
        "text": {"status": "generated", "div": "<div xmlns=\"http://www.w3.org/1999/xhtml\">Thaddeus O. Brightwater, born 1961-04-22</div>"},
        "identifier": [
            {"type": cc("http://terminology.hl7.org/CodeSystem/v2-0203", "MR", "Medical record number"), "system": "urn:oid:2.16.840.1.113883.19.5", "value": "MRN771030"},
            {"type": cc("http://terminology.hl7.org/CodeSystem/v2-0203", "SS", "Social Security number"), "system": "http://hl7.org/fhir/sid/us-ssn", "value": "999-83-1167"},
        ],
        "active": True,
        "name": [{"use": "official", "family": "Brightwater", "given": ["Thaddeus", "O"], "text": "Thaddeus O. Brightwater"}],
        "telecom": [{"system": "phone", "value": "(503) 555-0187", "use": "mobile"}, {"system": "email", "value": "t.brightwater@example.org"}],
        "gender": "male",
        "birthDate": "1961-04-22",
        "address": [{"use": "home", "line": ["77 Larkspur Hollow Road"], "city": "Cinderwood", "state": "OR", "postalCode": "97214", "country": "USA"}],
        "maritalStatus": cc("http://terminology.hl7.org/CodeSystem/v3-MaritalStatus", "M", "Married"),
        "generalPractitioner": [{"reference": "Practitioner/prac-3310", "display": "Dr. Imogen Faraday"}],
        "managingOrganization": {"reference": "Organization/org-cedar"},
    }


def practitioner():
    return {"resourceType": "Practitioner", "id": "prac-3310",
            "identifier": [{"system": "http://hl7.org/fhir/sid/us-npi", "value": "1999993310"}],
            "name": [{"family": "Faraday", "given": ["Imogen"], "prefix": ["Dr."]}], "gender": "female"}


def organization():
    return {"resourceType": "Organization", "id": "org-cedar", "active": True, "name": "Cedar Hollow Family Clinic",
            "telecom": [{"system": "phone", "value": "(503) 555-0100"}],
            "address": [{"line": ["1200 Quarry Street"], "city": "Cinderwood", "state": "OR", "postalCode": "97214"}]}


def main():
    os.makedirs(OUT, exist_ok=True)
    p = patient()
    doc = practitioner()
    org = organization()
    resources = [p, doc, org]
    visits = ["2025-11-04", "2026-01-13", "2026-03-10", "2026-05-12", "2026-07-21", "2026-09-15", "2026-11-02"]
    encounters = []
    for i, day in enumerate(visits):
        e = {"resourceType": "Encounter", "id": f"enc-{i + 1:03d}", "status": "finished",
             "class": {"system": "http://terminology.hl7.org/CodeSystem/v3-ActCode", "code": "AMB", "display": "ambulatory"},
             "type": [cc(SCT, "185349003", "Encounter for check up")],
             "subject": ref(p), "participant": [{"individual": {"reference": "Practitioner/prac-3310"}}],
             "period": {"start": f"{day}T09:00:00-08:00", "end": f"{day}T09:30:00-08:00"},
             "reasonCode": [cc(SCT, "44054006", "Diabetes mellitus type 2")] if i % 2 == 0 else [cc(SCT, "38341003", "Hypertensive disorder")],
             "serviceProvider": {"reference": "Organization/org-cedar"}}
        encounters.append(e)
    resources += encounters
    resources += [
        {"resourceType": "Condition", "id": "cond-dm2",
         "clinicalStatus": cc("http://terminology.hl7.org/CodeSystem/condition-clinical", "active", "Active"),
         "verificationStatus": cc("http://terminology.hl7.org/CodeSystem/condition-ver-status", "confirmed", "Confirmed"),
         "category": [cc("http://terminology.hl7.org/CodeSystem/condition-category", "problem-list-item", "Problem List Item")],
         "code": cc(SCT, "44054006", "Diabetes mellitus type 2"), "subject": ref(p), "onsetDateTime": "2019-06-01", "recordedDate": "2019-06-11"},
        {"resourceType": "Condition", "id": "cond-htn",
         "clinicalStatus": cc("http://terminology.hl7.org/CodeSystem/condition-clinical", "active", "Active"),
         "code": cc(SCT, "38341003", "Hypertensive disorder"), "subject": ref(p), "onsetDateTime": "2016-02-14", "recordedDate": "2016-02-20"},
        {"resourceType": "Condition", "id": "cond-ankle",
         "clinicalStatus": cc("http://terminology.hl7.org/CodeSystem/condition-clinical", "resolved", "Resolved"),
         "code": cc(SCT, "44465007", "Sprain of ankle"), "subject": ref(p), "onsetDateTime": "2026-03-02", "abatementDateTime": "2026-04-20",
         "encounter": {"reference": "Encounter/enc-003"}},
        {"resourceType": "AllergyIntolerance", "id": "allergy-pcn",
         "clinicalStatus": cc("http://terminology.hl7.org/CodeSystem/allergyintolerance-clinical", "active", "Active"),
         "type": "allergy", "category": ["medication"], "criticality": "high",
         "code": cc(RXNORM, "7980", "Penicillin G"), "patient": ref(p), "recordedDate": "2008-10-03",
         "reaction": [{"manifestation": [cc(SCT, "271807003", "Eruption of skin")], "severity": "moderate"}]},
        {"resourceType": "MedicationRequest", "id": "medreq-metformin", "status": "active", "intent": "order",
         "medicationCodeableConcept": cc(RXNORM, "860975", "metformin hydrochloride 500 MG Extended Release Oral Tablet"),
         "subject": ref(p), "authoredOn": "2019-06-11", "requester": {"reference": "Practitioner/prac-3310"},
         "dosageInstruction": [{"text": "Take 2 tablets by mouth once a day with the evening meal"}]},
        {"resourceType": "MedicationRequest", "id": "medreq-lisinopril", "status": "active", "intent": "order",
         "medicationCodeableConcept": cc(RXNORM, "314077", "lisinopril 20 MG Oral Tablet"),
         "subject": ref(p), "authoredOn": "2016-02-20", "requester": {"reference": "Practitioner/prac-3310"},
         "dosageInstruction": [{"text": "Take 1 tablet by mouth once a day"}]},
        {"resourceType": "Immunization", "id": "imm-flu-2025", "status": "completed",
         "vaccineCode": cc("http://hl7.org/fhir/sid/cvx", "150", "Influenza, injectable, quadrivalent, preservative free"),
         "patient": ref(p), "occurrenceDateTime": "2025-11-04", "lotNumber": "FLU25-K19", "encounter": {"reference": "Encounter/enc-001"}},
        {"resourceType": "Immunization", "id": "imm-tdap", "status": "completed",
         "vaccineCode": cc("http://hl7.org/fhir/sid/cvx", "115", "Tdap"), "patient": ref(p), "occurrenceDateTime": "2026-03-10",
         "encounter": {"reference": "Encounter/enc-003"}},
        {"resourceType": "Procedure", "id": "proc-retina", "status": "completed",
         "code": cc(SCT, "314971001", "Diabetic retinopathy screening"), "subject": ref(p), "performedDateTime": "2026-05-12",
         "encounter": {"reference": "Encounter/enc-004"}},
    ]
    # Vital signs and labs at each visit: blood pressure, weight, heart rate, HbA1c and glucose.
    a1c = [8.4, 8.1, 7.7, 7.4, 7.2, 7.0, 6.8]
    weight = [104.2, 103.5, 102.1, 101.0, 100.4, 99.1, 98.6]
    sys_bp = [148, 144, 141, 136, 133, 131, 128]
    dia_bp = [92, 90, 88, 86, 84, 83, 81]
    obs_ids = []
    for i, day in enumerate(visits):
        enc = {"reference": f"Encounter/enc-{i + 1:03d}"}
        when = f"{day}T09:10:00-08:00"
        bp = {"resourceType": "Observation", "id": f"obs-bp-{i + 1:03d}", "status": "final",
              "category": [cc(OBS_CAT, "vital-signs", "Vital Signs")], "code": cc(LOINC, "85354-9", "Blood pressure panel"),
              "subject": ref(p), "encounter": enc, "effectiveDateTime": when,
              "component": [
                  {"code": cc(LOINC, "8480-6", "Systolic blood pressure"), "valueQuantity": quantity(sys_bp[i], "mmHg", "mm[Hg]")},
                  {"code": cc(LOINC, "8462-4", "Diastolic blood pressure"), "valueQuantity": quantity(dia_bp[i], "mmHg", "mm[Hg]")}]}
        if sys_bp[i] >= 140:
            bp["interpretation"] = [cc(INTERP, "H", "High")]
        wt = {"resourceType": "Observation", "id": f"obs-wt-{i + 1:03d}", "status": "final",
              "category": [cc(OBS_CAT, "vital-signs", "Vital Signs")], "code": cc(LOINC, "29463-7", "Body weight"),
              "subject": ref(p), "encounter": enc, "effectiveDateTime": when, "valueQuantity": quantity(weight[i], "kg", "kg")}
        hr = {"resourceType": "Observation", "id": f"obs-hr-{i + 1:03d}", "status": "final",
              "category": [cc(OBS_CAT, "vital-signs", "Vital Signs")], "code": cc(LOINC, "8867-4", "Heart rate"),
              "subject": ref(p), "encounter": enc, "effectiveDateTime": when, "valueQuantity": quantity(rng.randint(66, 84), "beats/minute", "/min")}
        hb = {"resourceType": "Observation", "id": f"obs-a1c-{i + 1:03d}", "status": "final",
              "category": [cc(OBS_CAT, "laboratory", "Laboratory")], "code": cc(LOINC, "4548-4", "Hemoglobin A1c/Hemoglobin.total in Blood"),
              "subject": ref(p), "encounter": enc, "effectiveDateTime": f"{day}T08:40:00-08:00", "issued": f"{day}T13:02:00-08:00",
              "valueQuantity": quantity(a1c[i], "%", "%"),
              "referenceRange": [{"low": quantity(4.0, "%", "%"), "high": quantity(5.6, "%", "%")}],
              "interpretation": [cc(INTERP, "H", "High")]}
        glu = {"resourceType": "Observation", "id": f"obs-glu-{i + 1:03d}", "status": "final",
               "category": [cc(OBS_CAT, "laboratory", "Laboratory")], "code": cc(LOINC, "2345-7", "Glucose [Mass/volume] in Serum or Plasma"),
               "subject": ref(p), "encounter": enc, "effectiveDateTime": f"{day}T08:40:00-08:00",
               "valueQuantity": quantity(rng.randint(118, 176), "mg/dL", "mg/dL"),
               "referenceRange": [{"low": quantity(70, "mg/dL", "mg/dL"), "high": quantity(99, "mg/dL", "mg/dL")}]}
        resources += [bp, wt, hr, hb, glu]
        obs_ids += [hb["id"], glu["id"]]
    resources.append({"resourceType": "DiagnosticReport", "id": "dr-2026-11", "status": "final",
                      "category": [cc("http://terminology.hl7.org/CodeSystem/v2-0074", "LAB", "Laboratory")],
                      "code": cc(LOINC, "24323-8", "Comprehensive metabolic 2000 panel - Serum or Plasma"), "subject": ref(p),
                      "encounter": {"reference": "Encounter/enc-007"}, "effectiveDateTime": "2026-11-02T08:40:00-08:00",
                      "issued": "2026-11-02T13:02:00-08:00", "performer": [{"reference": "Organization/org-cedar"}],
                      "result": [{"reference": "Observation/obs-a1c-007"}, {"reference": "Observation/obs-glu-007"}],
                      "conclusion": "HbA1c improving; still above goal."})
    bundle = {"resourceType": "Bundle", "id": "everything-771030", "type": "searchset", "total": len(resources),
              "link": [{"relation": "self", "url": "https://fhir.example.org/r4/Patient/pat-771030/$everything"}],
              "entry": [{"fullUrl": f"https://fhir.example.org/r4/{r['resourceType']}/{r['id']}", "resource": r,
                         "search": {"mode": "match" if r["resourceType"] != "Practitioner" and r["resourceType"] != "Organization" else "include"}}
                        for r in resources]}
    with open(os.path.join(OUT, "patient-everything.json"), "w") as f:
        json.dump(bundle, f, indent=2)
        f.write("\n")

    # Bulk data: observations for two patients, one per line.
    lines = []
    for n, (pid, start) in enumerate([("pat-771030", 120), ("pat-204517", 96)]):
        for k in range(12):
            day = f"2026-{(k % 12) + 1:02d}-{10 + n:02d}"
            lines.append({"resourceType": "Observation", "id": f"bulk-{pid[-6:]}-{k + 1:02d}", "status": "final",
                          "category": [cc(OBS_CAT, "vital-signs", "Vital Signs")], "code": cc(LOINC, "8867-4", "Heart rate"),
                          "subject": {"reference": f"Patient/{pid}"}, "effectiveDateTime": day,
                          "valueQuantity": quantity(start - k * 2 + rng.randint(-3, 3), "beats/minute", "/min")})
    with open(os.path.join(OUT, "observations.ndjson"), "w") as f:
        for r in lines:
            f.write(json.dumps(r, separators=(",", ":")) + "\n")

    # A transaction to load a new patient and a condition.
    tx_patient = {"resourceType": "Patient", "name": [{"family": "Wexley", "given": ["Corin"]}], "gender": "female", "birthDate": "1990-12-01"}
    tx = {"resourceType": "Bundle", "type": "transaction", "entry": [
        {"fullUrl": "urn:uuid:0d3c8e1e-7b5a-4f7e-9a6c-2b1f4e5d6c70", "resource": tx_patient, "request": {"method": "POST", "url": "Patient"}},
        {"fullUrl": "urn:uuid:4a9e2b77-1c3d-4e5f-8a9b-0c1d2e3f4a5b", "resource": {
            "resourceType": "Condition", "clinicalStatus": cc("http://terminology.hl7.org/CodeSystem/condition-clinical", "active", "Active"),
            "code": cc(SCT, "195967001", "Asthma"), "subject": {"reference": "urn:uuid:0d3c8e1e-7b5a-4f7e-9a6c-2b1f4e5d6c70"}},
         "request": {"method": "POST", "url": "Condition"}}]}
    with open(os.path.join(OUT, "transaction.json"), "w") as f:
        json.dump(tx, f, indent=2)
        f.write("\n")

    # A Bundle with mistakes in it, for the Problems tab.
    bad = {"resourceType": "Bundle", "type": "collection", "entry": [
        {"fullUrl": "urn:uuid:11111111-2222-4333-8444-555555555555", "resource": {
            "resourceType": "Patient", "id": "pat-bad-1", "gender": "F", "birthDate": "1985-02-30",
            "name": {"family": "Oddment", "given": ["Pell"]}, "favouriteColour": "teal",
            "telecom": [{"system": "phone", "value": ""}],
            "contact": [{"relationship": [cc("http://terminology.hl7.org/CodeSystem/v2-0131", "N", "Next-of-Kin")]}]}},
        {"fullUrl": "urn:uuid:11111111-2222-4333-8444-555555555555", "resource": {
            "resourceType": "Observation", "id": "obs-bad-1", "status": "done",
            "code": cc(LOINC, "8867-4", "Heart rate"), "subject": {"reference": "Patient/pat-missing"},
            "valueQuantity": {"value": "seventy", "unit": "/min"},
            "dataAbsentReason": cc("http://terminology.hl7.org/CodeSystem/data-absent-reason", "unknown", "Unknown"),
            "effectivePeriod": {"start": "2026-05-02T10:00:00Z", "end": "2026-05-01T10:00:00Z"}}},
        {"fullUrl": "urn:uuid:66666666-7777-4888-9999-000000000000", "resource": {
            "resourceType": "Encounter", "id": "enc-bad-1", "class": {"code": "AMB"},
            "subject": {"reference": "Practitioner/prac-3310"}}},
    ]}
    with open(os.path.join(OUT, "invalid-bundle.json"), "w") as f:
        json.dump(bad, f, indent=2)
        f.write("\n")
    print("wrote", ", ".join(sorted(os.listdir(OUT))))


if __name__ == "__main__":
    main()
