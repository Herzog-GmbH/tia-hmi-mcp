"""Live-Test zum Feldbefund vom 26.11.2026 (tia-hmi 0.9.1): Skriptmodule mit Hilfsfunktionen im globalen Bereich
und Meldetexte in mehreren Sprachen an einem Unified-Geraet, gedacht fuer ein Unified Basic Panel (MTP700).

    python test_live_skript_meldung.py <TiaHmiMcp.exe> <Arbeitsordner> [HMI-Name]

Legt ein Skriptmodul T<Zeit>_Mod und eine Bitmeldung M<Zeit> an und laesst beides stehen (Openness kann Skriptmodule
nicht loeschen). Speichert nichts.
"""
import json
import os
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from mcp_client import McpClient  # noqa: E402

OPENNESS = os.environ.get("TiaPortalV21Dir", r"D:\Programme\Tia Portal Siemens\Portal V21\PublicAPI\V21\net48")
results = []

GLOBAL = """var DEBUG = false;
function txt(a) {
  return String(a);
}
async function fileExists(p) {
  return false;
}
function cleanValue(v) {
  return v === undefined ? "" : v;
}"""

CODE = """export function SaveRecipe(n) {
  return txt(cleanValue(n));
}
export async function LoadRecipe(n) {
  return await fileExists(n);
}"""


def check(name, condition, info=""):
    results.append((name, bool(condition)))
    text = str(info).replace("\n", " ")[:900] if not condition else ""
    print(("OK    " if condition else "FEHLER"), name, ("| " + text) if text else "", flush=True)
    return bool(condition)


def dump(document):
    return json.dumps(document, ensure_ascii=False)


def before_marker(code):
    return code.split("***End of Global definition area***")[0]


def main():
    exe, work = sys.argv[1:3]
    hmi_name = sys.argv[3] if len(sys.argv) > 3 else "HMI_RT_1"
    os.makedirs(work, exist_ok=True)
    run = time.strftime("%H%M%S")
    module = f"T{run}_Mod"
    alarm = f"M{run}"
    hmi = McpClient(exe, ["--openness-dir", OPENNESS, "--arbeitsordner", work])
    try:
        print("Server", hmi.server, "Modul", module, "Meldung", alarm, flush=True)
        dev = hmi.call("hmi_geraete")
        languages = dev.get("projektsprachen") or []
        if not languages:
            # Der erste Aufruf wartet oft auf die Openness-Freigabe in TIA, dann fehlen die Sprachen noch.
            languages = hmi.call("hmi_geraete").get("projektsprachen") or []
        print("Sprachen", languages, flush=True)

        # ---------- Skriptmodule ----------
        made = hmi.call("hmi_unified_skript", aktion="schreiben", modul=module, hmi=hmi_name, code=CODE, **{"global": GLOBAL})
        check("Skript: global mit Hilfsfunktionen und code getrennt angelegt", made.get("angewendet") is True and "kontrolle" in made, dump(made)[:800])
        read = hmi.call("hmi_unified_skript", aktion="lesen", modul=module, hmi=hmi_name)
        code = read.get("code", "")
        aufbau = read.get("aufbau", {})
        check("Skript: eine Bereichsgrenze, zwei Projektfunktionen", aufbau.get("bereichsgrenzen") == 1 and sorted(aufbau.get("projektfunktionen", [])) == ["LoadRecipe", "SaveRecipe"], dump(aufbau))
        head = before_marker(code)
        check("Skript: Hilfsfunktionen stehen unveraendert im globalen Bereich", "function txt(a)" in head and "async function fileExists(p)" in head and "function cleanValue(v)" in head and "export" not in head, code[:600])
        check("Skript: keine Hilfsfunktion als export", "export function txt" not in code and "export async function fileExists" not in code and "export function cleanValue" not in code, code[:600])
        check("Skript: lesen ohne Hinweis", "hinweis" not in read, dump(read)[:400])

        again = hmi.call("hmi_unified_skript", aktion="schreiben", modul=module, hmi=hmi_name, code=code)
        check("Skript: ganzes Modul wie aus lesen zurueckgeschrieben", again.get("angewendet") is True and any("Bereichsgrenze in code" in n for n in again.get("hinweise", [])), dump(again)[:800])
        read2 = hmi.call("hmi_unified_skript", aktion="lesen", modul=module, hmi=hmi_name)
        check("Skript: nach dem Zurueckschreiben weiter genau eine Grenze", read2.get("aufbau", {}).get("bereichsgrenzen") == 1 and read2.get("code") == code, dump(read2.get("aufbau")))

        whole = GLOBAL + "\n" + CODE
        third = hmi.call("hmi_unified_skript", aktion="schreiben", modul=module, hmi=hmi_name, code=whole)
        read3 = hmi.call("hmi_unified_skript", aktion="lesen", modul=module, hmi=hmi_name)
        check("Skript: Modul ohne Grenze, Hilfsfunktionen vor der ersten export function", third.get("angewendet") is True and read3.get("aufbau", {}).get("bereichsgrenzen") == 1 and "function cleanValue" in before_marker(read3.get("code", "")), dump(third)[:600])

        bad = hmi.call("hmi_unified_skript", aktion="schreiben", modul=module, hmi=hmi_name,
                       code="export function A() {\n  return 1;\n}\nfunction hilfe() {\n  return 2;\n}\n")
        check("Skript: Hilfsfunktion zwischen export functions abgelehnt", bad.get("_isError") or bad.get("angewendet") is False, dump(bad)[:600])
        check("Skript: Ablehnung aendert nichts", hmi.call("hmi_unified_skript", aktion="lesen", modul=module, hmi=hmi_name).get("code") == read3.get("code"), "")

        undone = hmi.call("hmi_undo")
        check("Skript: hmi_undo nimmt den letzten Schreibvorgang zurueck", undone.get("angewendet") is True, dump(undone)[:400])
        after = hmi.call("hmi_unified_skript", aktion="lesen", modul=module, hmi=hmi_name)
        check("Skript: Stand nach Undo hat eine Grenze und beide Funktionen", after.get("aufbau", {}).get("bereichsgrenzen") == 1 and len(after.get("aufbau", {}).get("projektfunktionen", [])) == 2, dump(after.get("aufbau")))

        # ---------- Meldungen: Text in mehreren Sprachen (Feldbefund: TIA beendet) ----------
        texts = {lang: f"Test {lang} {run}" for lang in languages[:3]} if languages else {"de-DE": f"Test {run}"}
        made = hmi.call("hmi_unified_daten", hmi=hmi_name, operationen=[{"aktion": "meldung_anlegen", "art": "diskret", "name": alarm, "eigenschaften": {"text": "Anlegen"}}])
        check("Meldung: anlegen mit Text", made.get("angewendet") is True, dump(made)[:600])
        changed = hmi.call("hmi_unified_daten", hmi=hmi_name, operationen=[{"aktion": "meldung_aendern", "art": "diskret", "name": alarm, "eigenschaften": {"text": texts}}])
        check("Meldung: Text in " + ", ".join(texts) + " geaendert, TIA lebt", changed.get("angewendet") is True, dump(changed)[:800])
        alive = hmi.call("hmi_geraete")
        check("Meldung: TIA antwortet danach noch", not alive.get("_isError") and alive.get("hmi"), dump(alive)[:300])
        renamed = hmi.call("hmi_unified_daten", hmi=hmi_name, operationen=[{"aktion": "meldung_aendern", "art": "diskret", "name": alarm, "neuerName": alarm + "_neu", "eigenschaften": {"prioritaet": 3}}])
        check("Meldung: umbenennen typisiert", renamed.get("angewendet") is True, dump(renamed)[:600])
        undone = hmi.call("hmi_undo")
        check("Meldung: Undo von Umbenennen und Prioritaet", undone.get("angewendet") is True, dump(undone)[:600])
        undone = hmi.call("hmi_undo")
        check("Meldung: Undo der Textaenderung", undone.get("angewendet") is True, dump(undone)[:600])
        again = hmi.call("hmi_unified_daten", hmi=hmi_name, operationen=[{"aktion": "meldung_aendern", "art": "diskret", "name": alarm, "eigenschaften": {"text": texts}}])
        check("Meldung: Text erneut gesetzt (bleibt stehen zum Nachsehen)", again.get("angewendet") is True, dump(again)[:600])
        audit = hmi.call("hmi_unified_daten", hmi=hmi_name, operationen=[{"aktion": "meldung_aendern", "art": "diskret", "name": alarm, "eigenschaften": {"AuditClass": "x"}}])
        check("Meldung: AuditClass wird abgelehnt, ohne TIA anzufassen", audit.get("angewendet") is False and "AuditClass" in dump(audit), dump(audit)[:600])
        deleted = hmi.call("hmi_unified_daten", hmi=hmi_name, operationen=[{"aktion": "meldung_loeschen", "art": "diskret", "name": alarm}])
        check("Meldung: loeschen", deleted.get("angewendet") is True, dump(deleted)[:600])
        back = hmi.call("hmi_undo")
        check("Meldung: Undo des Loeschens legt sie wieder an", back.get("angewendet") is True, dump(back)[:600])
    finally:
        hmi.close()
    bad = [n for n, ok in results if not ok]
    print(f"\nErgebnis: {len(results) - len(bad)}/{len(results)} OK", flush=True)
    sys.exit(1 if bad else 0)


if __name__ == "__main__":
    main()
