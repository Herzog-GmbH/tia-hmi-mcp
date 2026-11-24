"""Live-Test von plc_opcua (OPC-UA-Server-Schnittstellen, ab tia-hmi 0.9.0) gegen das offene Referenzprojekt.

    python test_live_opcua.py <TiaHmiMcp.exe> <TiaMcpServer.exe> <Arbeitsordner> [PLC]

Legt eine Variablentabelle mit zwei Variablen und eine Server-Schnittstelle mit eindeutigem Namen an, nimmt ein Feld auf,
prueft Ruecknahme bei einem Knoten auf eine fehlende Variable, kaputtes XML, hmi_undo, Loeschen und Wiederherstellen,
den Nur-Lesen-Modus und die Ablehnung von SIMATIC-Schnittstellen. Speichert nicht. Die CPU braucht einen OPC-UA-Server (S7-1500, S7-1200 G2).
"""
import json
import os
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from mcp_client import McpClient  # noqa: E402

OPENNESS = os.environ.get("TiaPortalV21Dir", r"D:\Programme\Tia Portal Siemens\Portal V21\PublicAPI\V21\net48")
results = []


def check(name, condition, info=""):
    results.append((name, bool(condition)))
    text = str(info).replace("\n", " ")[:600] if not condition else ""
    print(("OK    " if condition else "FEHLER"), name, ("| " + text) if text else "", flush=True)
    return bool(condition)


def dump(document):
    return json.dumps(document, ensure_ascii=False)


NODESET = """<?xml version="1.0" encoding="utf-8"?>
<UANodeSet xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd" xmlns:si="http://www.siemens.com/OPCUA/2017/SimaticNodeSetExtensions">
  <NamespaceUris>
    <Uri>http://{ns}</Uri>
  </NamespaceUris>
  <Models>
    <Model ModelUri="http://{ns}" Version="1.0.0" PublicationDate="2026-11-24T00:00:00Z">
      <RequiredModel ModelUri="http://opcfoundation.org/UA/" Version="1.04" PublicationDate="2019-05-01T00:00:00Z" />
    </Model>
  </Models>
  <Aliases>
    <Alias Alias="Int16">i=4</Alias>
    <Alias Alias="Organizes">i=35</Alias>
    <Alias Alias="HasTypeDefinition">i=40</Alias>
  </Aliases>
  <UAObject NodeId="ns=1;i=1" BrowseName="1:{ns}">
    <DisplayName>{ns}</DisplayName>
    <References>
      <Reference ReferenceType="HasTypeDefinition">i=61</Reference>
      <Reference ReferenceType="Organizes" IsForward="false">i=85</Reference>
      <Reference ReferenceType="Organizes">ns=1;i=2</Reference>
    </References>
  </UAObject>
{node}</UANodeSet>
"""

NODE = """  <UAVariable NodeId="ns=1;i={nid}" BrowseName="1:{name}" ParentNodeId="ns=1;i=1" DataType="Int16" AccessLevel="1">
    <DisplayName>{name}</DisplayName>
    <References>
      <Reference ReferenceType="HasTypeDefinition">i=63</Reference>
      <Reference ReferenceType="Organizes" IsForward="false">ns=1;i=1</Reference>
    </References>
    <Extensions>
      <Extension>
        <si:VariableMapping>{mapping}</si:VariableMapping>
      </Extension>
    </Extensions>
  </UAVariable>
"""


def with_node(xml, nid, name, mapping):
    """Einen Knoten so ergaenzen, wie ein Agent es mit Edit tut: Verweis am Objekt und den Knoten selbst."""
    xml = xml.replace('<Reference ReferenceType="Organizes">ns=1;i=2</Reference>',
                      '<Reference ReferenceType="Organizes">ns=1;i=2</Reference>\n      <Reference ReferenceType="Organizes">ns=1;i=%d</Reference>' % nid, 1)
    return xml.replace("</UANodeSet>", NODE.format(nid=nid, name=name, mapping=mapping) + "</UANodeSet>")


def main():
    hmi_exe, tia_exe, work = sys.argv[1:4]
    plc = sys.argv[4] if len(sys.argv) > 4 else "PLC_1516"
    os.makedirs(work, exist_ok=True)
    run = time.strftime("%H%M%S")
    hmi = McpClient(hmi_exe, ["--openness-dir", OPENNESS, "--arbeitsordner", work])
    tia = McpClient(tia_exe, ["--access-mode", "produktiv", "--worker-timeout-minutes", "15"], {"TiaPortalV21Dir": OPENNESS})
    name = f"T{run}_OpcUa"
    table, tag_a, tag_b = f"T{run}_OpcUaTags", f"T{run}_A", f"T{run}_B"
    try:
        bound = tia.call("bind_project")
        check("TIA-MCP bindet", bound.get("success"), dump(bound)[:300])
        made = tia.call("plc_write", operations=[
            dict(operationId="t", operation="create_tag_table", plcName=plc, tableName=table),
            dict(operationId="a", operation="create_tag", plcName=plc, tableName=table, name=tag_a, dataType="Int", logicalAddress="%MW230"),
            dict(operationId="b", operation="create_tag", plcName=plc, tableName=table, name=tag_b, dataType="Int", logicalAddress="%MW232")])
        check("Variablen fuer die Schnittstelle", made.get("success"), dump(made)[:400])

        listed = hmi.call("plc_opcua", aktion="liste", plc=plc)
        if not check("liste", "serverSchnittstellen" in listed, dump(listed)[:400]):
            return

        first = os.path.join(work, f"{name}_neu.xml")
        base = NODESET.format(ns=name, node=NODE.format(nid=2, name="A", mapping=f'"{tag_a}"'))
        with open(first, "w", encoding="utf-8") as f:
            f.write(base)
        created = hmi.call("plc_opcua", aktion="einspielen", plc=plc, name=name, datei=first, anlegen=True)
        check("Neue Schnittstelle anlegen", created.get("angewendet") is True and f'"{tag_a}"' in created.get("neu", []) and created.get("undo"), dump(created)[:600])
        again = hmi.call("plc_opcua", aktion="einspielen", plc=plc, name=name, datei=first, anlegen=True)
        check("anlegen bei vorhandener Schnittstelle wird abgelehnt", again.get("_isError") and "gibt es schon" in dump(again), dump(again)[:300])
        missing = hmi.call("plc_opcua", aktion="einspielen", plc=plc, name=name + "_X", datei=first)
        check("Ohne anlegen keine neue Schnittstelle", missing.get("_isError") and "anlegen" in dump(missing), dump(missing)[:300])

        read = hmi.call("plc_opcua", aktion="lesen", plc=plc, name=name)
        check("lesen nennt Datei und Variable", read.get("art") == "server" and os.path.isfile(read.get("datei", "")) and read.get("plcVariablen") == 1, dump(read)[:400])

        # Ein Feld aufnehmen, ausgehend von der exportierten Datei.
        with open(read["datei"], encoding="utf-8") as f:
            exported = f.read()
        second = os.path.join(work, f"{name}_feld.xml")
        with open(second, "w", encoding="utf-8") as f:
            f.write(with_node(exported, 3, "B", f'"{tag_b}"'))
        added = hmi.call("plc_opcua", aktion="einspielen", plc=plc, name=name, datei=second)
        check("Feld aufnehmen", added.get("angewendet") is True and added.get("neu") == [f'"{tag_b}"'] and added.get("entfernt") == [] and added.get("knotenNachher") == 3, dump(added)[:600])
        check("Sicherung vorher liegt vor", os.path.isfile(added.get("sicherung", "")), dump(added)[:300])

        # Knoten auf eine Variable, die es nicht gibt: TIA warnt nur, der Server nimmt zurueck.
        bad = os.path.join(work, f"{name}_falsch.xml")
        with open(bad, "w", encoding="utf-8") as f:
            f.write(with_node(exported, 3, "Fehlt", f'"T{run}_GibtEsNicht"'))
        rejected = hmi.call("plc_opcua", aktion="einspielen", plc=plc, name=name, datei=bad)
        check("Fehlende Variable wird zurueckgenommen", rejected.get("angewendet") is False and rejected.get("zurueckgenommen") is True and "GibtEsNicht" in dump(rejected.get("neueFehler")), dump(rejected)[:600])
        after = hmi.call("plc_opcua", aktion="lesen", plc=plc, name=name)
        check("Nach der Ruecknahme der vorige Stand", after.get("plcVariablen") == 2 and "GibtEsNicht" not in dump(after), dump(after)[:400])

        broken = os.path.join(work, f"{name}_kaputt.xml")
        with open(broken, "w", encoding="utf-8") as f:
            f.write(base[:-30])
        refused = hmi.call("plc_opcua", aktion="einspielen", plc=plc, name=name, datei=broken)
        check("Kaputtes XML wird vor TIA abgelehnt", refused.get("_isError") and "kein gueltiges XML" in dump(refused), dump(refused)[:300])

        undone = hmi.call("hmi_undo")
        check("hmi_undo nimmt das Feld zurueck", undone.get("angewendet") is True and "plc_opcua" in dump(undone.get("zurueckgenommen")), dump(undone)[:400])
        back = hmi.call("plc_opcua", aktion="lesen", plc=plc, name=name)
        check("Nach hmi_undo nur noch die erste Variable", back.get("plcVariablen") == 1 and tag_b not in dump(back.get("variablen")), dump(back)[:400])

        deleted = hmi.call("plc_opcua", aktion="loeschen", plc=plc, name=name)
        check("loeschen", deleted.get("angewendet") is True, dump(deleted)[:300])
        check("Geloeschte fehlt in liste", name not in dump(hmi.call("plc_opcua", aktion="liste", plc=plc)), "")
        restored = hmi.call("hmi_undo")
        check("hmi_undo stellt die geloeschte wieder her", restored.get("angewendet") is True, dump(restored)[:300])
        check("Wiederhergestellt mit Inhalt", hmi.call("plc_opcua", aktion="lesen", plc=plc, name=name).get("plcVariablen") == 1, "")

        simatic = [row.get("name") for row in listed.get("simaticSchnittstellen", [])]
        if simatic:
            refused = hmi.call("plc_opcua", aktion="einspielen", plc=plc, name=simatic[0], datei=first, anlegen=True)
            check("SIMATIC-Schnittstelle wird abgelehnt", refused.get("_isError") and "SIMATIC" in dump(refused), dump(refused)[:300])
        else:
            print("-- uebersprungen: keine SIMATIC-Schnittstelle in", plc)

        reader = McpClient(hmi_exe, ["--openness-dir", OPENNESS, "--arbeitsordner", work, "--access-mode", "read-only"])
        try:
            blocked = reader.call("plc_opcua", aktion="einspielen", plc=plc, name=name, datei=second)
            check("Nur-Lesen sperrt einspielen", blocked.get("_isError") and "nur lesend" in dump(blocked), dump(blocked)[:300])
            check("Nur-Lesen erlaubt lesen", reader.call("plc_opcua", aktion="lesen", plc=plc, name=name).get("plcVariablen") == 1, "")
        finally:
            reader.close()

        cleanup = hmi.call("plc_opcua", aktion="loeschen", plc=plc, name=name)
        check("Aufraeumen", cleanup.get("angewendet") is True, dump(cleanup)[:300])
    finally:
        hmi.close()
        tia.close()
    failed = [n for n, ok in results if not ok]
    print(f"\n{len(results) - len(failed)} OK, {len(failed)} FEHLER", flush=True)
    sys.exit(1 if failed else 0)


if __name__ == "__main__":
    main()
