// OPC-UA-Server-Schnittstellen einer Steuerung (plc_opcua): auflisten, als XML lesen, geaenderte XML einspielen, loeschen.
// Eine Server-Schnittstelle listet jedes freigegebene Feld einzeln. Ein neues DB-Feld kommt erst in den OPC-UA-Server,
// wenn es auch in der Schnittstelle steht: lesen, die Datei mit Edit ergaenzen, einspielen.
// Schutz wie bei plc_write: vorher sichern, vorher und nachher uebersetzen, bei neuen Uebersetzungsfehlern zuruecknehmen,
// zuruecklesen und vergleichen. Rueckgaengig ueber das Journal von hmi_undo.
// Openness V21: PlcSoftware.GetService<OpcUaProvider>().CommunicationGroup.ServerInterfaceGroup.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Siemens.Engineering;
using Siemens.Engineering.Compiler;
using Siemens.Engineering.SW;
using Siemens.Engineering.SW.OpcUa;

namespace Herzog.TiaHmi
{
    internal sealed class OpcUa
    {
        // So viele PLC-Variablen nennt eine Antwort hoechstens je Liste. Der Rest steht in der Datei.
        internal const int MaxListed = 300;

        private readonly Options _options;
        private readonly Log _log;
        private readonly Journal _journal;

        public OpcUa(Options options, Log log, Journal journal)
        {
            _options = options;
            _log = log;
            _journal = journal;
        }

        public static bool Handles(string art)
        {
            return art != null && art.StartsWith("plc_opcua_", StringComparison.Ordinal);
        }

        private static ServerInterfaceGroup GroupOf(PlcSoftware plc)
        {
            OpcUaProvider provider = null;
            try { provider = plc.GetService<OpcUaProvider>(); }
            catch (EngineeringException) { }
            if (provider == null || provider.CommunicationGroup == null || provider.CommunicationGroup.ServerInterfaceGroup == null)
            {
                throw new ToolException("Die Steuerung " + plc.Name + " hat in Openness keine OPC-UA-Kommunikation (CPU ohne OPC-UA-Server?).");
            }
            return provider.CommunicationGroup.ServerInterfaceGroup;
        }

        private static ServerInterface FindServer(ServerInterfaceGroup group, string name)
        {
            foreach (ServerInterface s in group.ServerInterfaces)
            {
                if (string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)) return s;
            }
            return null;
        }

        private static string Names(ServerInterfaceGroup group)
        {
            var names = new List<string>();
            foreach (ServerInterface s in group.ServerInterfaces) names.Add(s.Name);
            return names.Count == 0 ? "keine" : string.Join(", ", names);
        }

        private string NewFile(string name, string suffix)
        {
            string dir = Path.Combine(_options.WorkDir, "opcua");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + "_" + Hmi.SafeFileName(name) + suffix + ".xml");
        }

        // Export legt die Datei neu an. Eine vorhandene Datei gleichen Namens wird vorher entfernt.
        private string ExportTo(Action<FileInfo> export, string name, string suffix)
        {
            string file = NewFile(name, suffix);
            if (File.Exists(file)) File.Delete(file);
            CrashGuard.Step("OPC UA: Export " + name);
            export(new FileInfo(file));
            if (!File.Exists(file)) throw new ToolException("TIA hat die Schnittstelle '" + name + "' nicht exportiert.");
            return file;
        }

        // ---------- plc_opcua ----------

        public Dictionary<string, object> Run(Project project, Dictionary<string, object> args)
        {
            string aktion = UnifiedEditor.Required(args, "aktion");
            PlcSoftware plc = PlcExtras.SelectPlc(project, UnifiedEditor.Text(args, "plc"));
            ServerInterfaceGroup group = GroupOf(plc);
            var result = new Dictionary<string, object> { { "projekt", project.Name }, { "plc", plc.Name } };
            switch (aktion)
            {
                case "liste": return List(group, result);
                case "lesen": return Read(group, UnifiedEditor.Required(args, "name"), result);
                case "einspielen": return Apply(project, plc, group, args, result);
                case "loeschen": return Delete(project, plc, group, UnifiedEditor.Required(args, "name"), result);
                default: throw new ToolException("aktion '" + aktion + "' gibt es nicht. Erlaubt: liste, lesen, einspielen, loeschen.");
            }
        }

        private static Dictionary<string, object> List(ServerInterfaceGroup group, Dictionary<string, object> result)
        {
            var servers = new List<object>();
            foreach (ServerInterface s in group.ServerInterfaces)
            {
                var row = new Dictionary<string, object> { { "name", s.Name } };
                TryAdd(row, "aktiv", () => s.Enabled);
                TryAdd(row, "kommentar", () => CommentOf(s.Comment));
                TryAdd(row, "geaendert", () => LocalTime(s.LastModified));
                servers.Add(row);
            }
            result["serverSchnittstellen"] = servers;
            var simatic = new List<object>();
            foreach (SimaticInterface s in group.SimaticInterfaces)
            {
                var row = new Dictionary<string, object> { { "name", s.Name } };
                TryAdd(row, "aktiv", () => s.Enabled);
                TryAdd(row, "geaendert", () => LocalTime(s.LastModified));
                simatic.Add(row);
            }
            if (simatic.Count > 0)
            {
                result["simaticSchnittstellen"] = simatic;
                result["simaticHinweis"] = SimaticReadOnly;
            }
            var references = new List<object>();
            foreach (ReferenceNamespace r in group.ReferenceNamespaces) references.Add(r.Name);
            if (references.Count > 0) result["referenzNamensraeume"] = references;
            result["hinweis"] = "Inhalt einer Schnittstelle: aktion lesen. Einspielen und loeschen gehen nur bei serverSchnittstellen (benutzerdefiniert).";
            return result;
        }

        // Openness V21 hat an SimaticInterface nur Export und Delete, kein Import (live 24.11.2026). Uebersetzen erneuert sie nicht:
        // Ein neues Feld im DB kommt erst in die Schnittstelle, wenn es der Mensch im Editor der Schnittstelle hinzufuegt.
        internal const string SimaticReadOnly =
            "SIMATIC-Server-Schnittstellen erzeugt TIA aus den gewaehlten PLC-Variablen. Openness V21 kann sie nur exportieren, nicht einspielen, und Uebersetzen nimmt neue DB-Felder nicht auf. " +
            "Ein neues Feld fuegt der Mensch in TIA hinzu: Steuerung > OPC UA-Kommunikation > Server-Schnittstellen > Schnittstelle oeffnen, das Feld aus dem DB in die Schnittstelle ziehen. Danach mit aktion lesen pruefen, dass es drin ist.";

        private static string LocalTime(DateTime t)
        {
            DateTime local = t.Kind == DateTimeKind.Utc ? t.ToLocalTime() : t;
            return local.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        }

        // Gibt es unter diesem Namen eine Schnittstelle, die sich nicht einspielen oder loeschen laesst? Dann ablehnen, bevor etwas passiert.
        private static void RefuseReadOnly(ServerInterfaceGroup group, string name)
        {
            foreach (SimaticInterface s in group.SimaticInterfaces)
            {
                if (string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    throw new ToolException("'" + s.Name + "' ist eine SIMATIC-Server-Schnittstelle. " + SimaticReadOnly + " Nichts geaendert.");
                }
            }
            foreach (ReferenceNamespace r in group.ReferenceNamespaces)
            {
                if (string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    throw new ToolException("'" + r.Name + "' ist ein Referenz-Namensraum, den aendert dieser Server nicht. Nichts geaendert.");
                }
            }
        }

        private static void TryAdd(Dictionary<string, object> row, string key, Func<object> read)
        {
            try
            {
                object v = read();
                if (v != null) row[key] = v;
            }
            catch (Exception ex)
            {
                if (ex is EngineeringSecurityException || ex is NonRecoverableException) throw;
            }
        }

        private static object CommentOf(MultilingualText comment)
        {
            if (comment == null) return null;
            Dictionary<string, object> texts = Unified.Texts(comment);
            return texts.Count == 0 ? null : texts;
        }

        private Dictionary<string, object> Read(ServerInterfaceGroup group, string name, Dictionary<string, object> result)
        {
            string file = null;
            string art = null;
            ServerInterface server = FindServer(group, name);
            if (server != null)
            {
                file = ExportTo(server.Export, server.Name, "");
                art = "server";
                result["name"] = server.Name;
            }
            if (file == null)
            {
                foreach (SimaticInterface s in group.SimaticInterfaces)
                {
                    if (!string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
                    file = ExportTo(s.Export, s.Name, "");
                    art = "simatic";
                    result["name"] = s.Name;
                    break;
                }
            }
            if (file == null)
            {
                foreach (ReferenceNamespace r in group.ReferenceNamespaces)
                {
                    if (!string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
                    file = ExportTo(r.Export, r.Name, "");
                    art = "referenz";
                    result["name"] = r.Name;
                    break;
                }
            }
            if (file == null) throw new ToolException("Schnittstelle '" + name + "' gibt es nicht. Server-Schnittstellen: " + Names(group) + ".");
            string xml = File.ReadAllText(file, Encoding.UTF8);
            result["art"] = art;
            result["datei"] = file;
            result["zeichen"] = xml.Length;
            AddSummary(result, OpcUaXml.Summarize(xml));
            result["hinweis"] = art == "server"
                ? "Aendern: die Datei mit Edit anpassen (z. B. einen vorhandenen Knoten als Vorlage kopieren und auf das neue Feld umstellen), dann aktion einspielen mit name und datei."
                : art == "simatic" ? SimaticReadOnly : "Ein Referenz-Namensraum laesst sich hier nur lesen.";
            return result;
        }

        private static void AddSummary(Dictionary<string, object> result, OpcUaSummary summary)
        {
            result["knoten"] = summary.NodeCount;
            result["plcVariablen"] = summary.Mappings.Count;
            result["variablen"] = summary.Mappings.Take(MaxListed).Cast<object>().ToList();
            if (summary.Mappings.Count > MaxListed) result["variablenGekuerzt"] = "Nur die ersten " + MaxListed + " genannt, alle stehen in der Datei.";
        }

        private Dictionary<string, object> Apply(Project project, PlcSoftware plc, ServerInterfaceGroup group, Dictionary<string, object> args, Dictionary<string, object> result)
        {
            string name = UnifiedEditor.Required(args, "name");
            string file = UnifiedEditor.Required(args, "datei");
            bool create = Flag(args, "anlegen");
            bool allowErrors = Flag(args, "fehlerErlauben");
            if (!File.Exists(file)) throw new ToolException("Datei nicht gefunden: " + file);
            string sentXml = File.ReadAllText(file, Encoding.UTF8);
            string problem = OpcUaXml.CheckFile(sentXml);
            if (problem != null) throw new ToolException(problem + " Nichts geaendert.");
            OpcUaSummary sent = OpcUaXml.Summarize(sentXml);

            RefuseReadOnly(group, name);
            ServerInterface server = FindServer(group, name);
            if (server == null && !create) throw new ToolException("Server-Schnittstelle '" + name + "' gibt es nicht. Vorhanden: " + Names(group) + ". Fuer eine neue anlegen true setzen.");
            if (server != null && create) throw new ToolException("Server-Schnittstelle '" + server.Name + "' gibt es schon. Zum Aendern ohne anlegen aufrufen.");

            // 1. Sichern.
            string backup = null;
            OpcUaSummary before = new OpcUaSummary();
            if (server != null)
            {
                name = server.Name;
                backup = ExportTo(server.Export, name, "_vorher");
                before = OpcUaXml.Summarize(File.ReadAllText(backup, Encoding.UTF8));
            }
            result["name"] = name;

            // 2. Vorher uebersetzen: Fehler, die schon bestehen, gehen nicht auf diese Aenderung.
            CompileState baseline = Compile(plc, "vorher");

            // 3. Einspielen. Lehnt TIA ab, steht der vorige Stand wieder da.
            try
            {
                if (server == null)
                {
                    CrashGuard.Step("OPC UA: Schnittstelle " + name + " anlegen");
                    server = group.ServerInterfaces.Create(name);
                }
                CrashGuard.Step("OPC UA: Import " + name);
                server.Import(new FileInfo(file));
            }
            catch (Exception ex)
            {
                if (ex is EngineeringSecurityException || ex is NonRecoverableException) throw;
                CrashGuard.Failed(ex);
                string restore = Restore(group, name, backup);
                throw new ToolException("TIA lehnt die Datei ab: " + UnifiedProps.Innermost(ex) + " " + restore);
            }

            // 4. Zuruecklesen und vergleichen.
            string after = ExportTo(server.Export, name, "_nachher");
            string afterXml = File.ReadAllText(after, Encoding.UTF8);
            OpcUaSummary now = OpcUaXml.Summarize(afterXml);

            // 5. Nachher uebersetzen, neue Fehler nehmen die Aenderung zurueck.
            // Warnungen an dieser Schnittstelle zaehlen wie Fehler: Ein Knoten auf ein Feld, das es nicht gibt, ist fuer TIA nur eine Warnung (live 24.11.2026).
            CompileState compiled = Compile(plc, "nachher");
            List<string> newErrors = OpcUaXml.NewErrors(baseline.Errors, compiled.Errors);
            List<string> newWarnings = OpcUaXml.NewErrors(baseline.Warnings, compiled.Warnings);
            List<string> ownWarnings = newWarnings.Where(w => OpcUaXml.ConcernsInterface(w, name)).ToList();
            List<string> otherWarnings = newWarnings.Except(ownWarnings).ToList();
            newErrors.AddRange(ownWarnings);
            bool worse = newErrors.Count > 0 || compiled.ErrorCount > baseline.ErrorCount;
            result["uebersetzt"] = new Dictionary<string, object>
            {
                { "fehlerVorher", baseline.ErrorCount }, { "fehlerNachher", compiled.ErrorCount }, { "warnungenVorher", baseline.WarningCount }, { "warnungenNachher", compiled.WarningCount }
            };
            if (worse)
            {
                result["neueFehler"] = newErrors.Count > 0 ? newErrors.Take(50).Cast<object>().ToList() : compiled.Errors.Take(50).Cast<object>().ToList();
            }
            if (otherWarnings.Count > 0) result["neueWarnungen"] = otherWarnings.Take(50).Cast<object>().ToList();
            if (worse && !allowErrors)
            {
                string restore = Restore(group, name, backup);
                CompileState again = Compile(plc, "nach der Ruecknahme");
                result["angewendet"] = false;
                result["zurueckgenommen"] = true;
                result["fehlerNachRuecknahme"] = again.ErrorCount;
                result["datei"] = file;
                result["ergebnis"] = "Zurueckgenommen: Die Aenderung erzeugte neue Uebersetzungsfehler oder Warnungen an dieser Schnittstelle (neueFehler), z. B. ein Knoten auf ein Feld, das es nicht gibt. " + restore +
                    " Die Datei korrigieren und erneut einspielen. Gehoeren die Fehler zu einem Zwischenschritt, fehlerErlauben true.";
                return result;
            }

            // 6. Ins Journal fuer hmi_undo.
            string hash = OpcUaXml.Hash(afterXml);
            var step = backup != null
                ? Journal.Step("plc_opcua_zurueck", "plc", plc.Name, "name", name, "datei", backup, "hash", hash)
                : Journal.Step("plc_opcua_loeschen", "plc", plc.Name, "name", name, "hash", hash);
            List<string> added = now.Mappings.Except(before.Mappings, StringComparer.Ordinal).ToList();
            List<string> removed = before.Mappings.Except(now.Mappings, StringComparer.Ordinal).ToList();
            string summary = (backup == null ? "Schnittstelle " + name + " angelegt" : "Schnittstelle " + name + " eingespielt") +
                (added.Count > 0 ? ", neu: " + string.Join(", ", added.Take(5)) + (added.Count > 5 ? " ..." : "") : "") +
                (removed.Count > 0 ? ", entfernt: " + string.Join(", ", removed.Take(5)) + (removed.Count > 5 ? " ..." : "") : "");
            string id = _journal.Add(UnifiedEditor.ProjectPath(project), "plc_opcua", plc.Name + ": " + summary, plc.Name, new List<Dictionary<string, object>> { step });
            if (id != null) result["undo"] = id;

            result["angewendet"] = true;
            result["knotenVorher"] = before.NodeCount;
            result["knotenNachher"] = now.NodeCount;
            result["neu"] = added.Take(MaxListed).Cast<object>().ToList();
            result["entfernt"] = removed.Take(MaxListed).Cast<object>().ToList();
            List<string> dropped = sent.Mappings.Except(now.Mappings, StringComparer.Ordinal).ToList();
            var differences = new List<object>();
            if (dropped.Count > 0) differences.Add("In der Datei, aber nach dem Import nicht in der Schnittstelle: " + string.Join(", ", dropped.Take(50)));
            if (now.NodeCount != sent.NodeCount) differences.Add("Knoten in der Datei: " + sent.NodeCount + ", nach dem Import: " + now.NodeCount + ".");
            if (differences.Count > 0) result["abweichungen"] = differences;
            result["zurueckgelesen"] = after;
            if (backup != null) result["sicherung"] = backup;
            result["ergebnis"] = (worse
                    ? "Eingespielt trotz neuer Fehler oder Warnungen an der Schnittstelle (fehlerErlauben, siehe neueFehler). Am Ende compile_check."
                    : "Eingespielt und uebersetzt, ohne neue Fehler." + (otherWarnings.Count > 0 ? " Neue Warnungen anderswo: neueWarnungen." : "")) +
                " Nicht gespeichert. Rueckgaengig mit hmi_undo. In die Steuerung kommt es erst mit dem Laden, das macht der Mensch.";
            return result;
        }

        private Dictionary<string, object> Delete(Project project, PlcSoftware plc, ServerInterfaceGroup group, string name, Dictionary<string, object> result)
        {
            RefuseReadOnly(group, name);
            ServerInterface server = FindServer(group, name);
            if (server == null) throw new ToolException("Server-Schnittstelle '" + name + "' gibt es nicht. Vorhanden: " + Names(group) + ".");
            name = server.Name;
            string backup = ExportTo(server.Export, name, "_vorher");
            bool enabled = true;
            try { enabled = server.Enabled; }
            catch (Exception ex) { if (ex is EngineeringSecurityException || ex is NonRecoverableException) throw; }
            CrashGuard.Step("OPC UA: Schnittstelle " + name + " loeschen");
            server.Delete();
            if (FindServer(group, name) != null) throw new ToolException("TIA hat die Schnittstelle '" + name + "' nicht geloescht.");
            string id = _journal.Add(UnifiedEditor.ProjectPath(project), "plc_opcua", plc.Name + ": Schnittstelle " + name + " geloescht", plc.Name,
                new List<Dictionary<string, object>> { Journal.Step("plc_opcua_wiederherstellen", "plc", plc.Name, "name", name, "datei", backup, "aktiv", enabled) });
            if (id != null) result["undo"] = id;
            result["name"] = name;
            result["sicherung"] = backup;
            result["angewendet"] = true;
            result["ergebnis"] = "Geloescht, nicht gespeichert. Rueckgaengig mit hmi_undo (der Kommentar der Schnittstelle kommt dabei nicht mit zurueck).";
            return result;
        }

        private static bool Flag(Dictionary<string, object> args, string key)
        {
            object v = UnifiedEditor.Member(args, key);
            if (v == null) return false;
            if (v is bool) return (bool)v;
            throw new ToolException("'" + key + "' muss true oder false sein.");
        }

        // Den Stand vor dem Aufruf wiederherstellen: vorige Datei einspielen oder die neu angelegte Schnittstelle loeschen.
        private string Restore(ServerInterfaceGroup group, string name, string backup)
        {
            try
            {
                ServerInterface server = FindServer(group, name);
                if (backup == null)
                {
                    if (server != null)
                    {
                        CrashGuard.Step("OPC UA: neue Schnittstelle " + name + " wieder loeschen");
                        server.Delete();
                    }
                    return "Die neu angelegte Schnittstelle ist wieder geloescht.";
                }
                if (server == null) server = group.ServerInterfaces.Create(name);
                CrashGuard.Step("OPC UA: vorigen Stand von " + name + " einspielen");
                server.Import(new FileInfo(backup));
                return "Der vorige Stand ist wieder eingespielt.";
            }
            catch (Exception ex)
            {
                if (ex is EngineeringSecurityException || ex is NonRecoverableException) throw;
                CrashGuard.Failed(ex);
                _log.Write("OPC UA: vorigen Stand von " + name + " nicht wiederherstellbar: " + ex);
                return "ACHTUNG: Der vorige Stand liess sich nicht wiederherstellen (" + UnifiedProps.Innermost(ex) + "). Sicherung: " + (backup ?? "keine, die Schnittstelle war neu") + ". Dem Nutzer sagen.";
            }
        }

        // ---------- Uebersetzen ----------

        internal sealed class CompileState
        {
            public int ErrorCount;
            public int WarningCount;
            public List<string> Errors = new List<string>();
            public List<string> Warnings = new List<string>();
        }

        private CompileState Compile(PlcSoftware plc, string when)
        {
            ICompilable compilable = plc.GetService<ICompilable>();
            if (compilable == null) throw new ToolException("TIA bietet fuer " + plc.Name + " kein Uebersetzen an.");
            CrashGuard.Step("OPC UA: " + plc.Name + " uebersetzen (" + when + ")");
            CompilerResult r = compilable.Compile();
            var state = new CompileState { ErrorCount = r.ErrorCount, WarningCount = r.WarningCount };
            CollectMessages(r.Messages, "", state.Errors, state.Warnings);
            _log.Write("OPC UA: " + plc.Name + " uebersetzt (" + when + "): " + r.ErrorCount + " Fehler, " + r.WarningCount + " Warnungen");
            return state;
        }

        // Blaetter mit Ort. Die Schlusszeile ohne Ort ("Compiling finished (errors: 0; warnings: 2)") aendert sich mit jeder Zahl und zaehlt nicht.
        private static void CollectMessages(CompilerResultMessageComposition list, string path, List<string> errors, List<string> warnings)
        {
            foreach (CompilerResultMessage m in list)
            {
                if (errors.Count + warnings.Count >= 1000) return;
                string where = string.IsNullOrEmpty(m.Path) ? path : (path.Length == 0 ? m.Path : path + "/" + m.Path);
                bool leaf = m.Messages == null || m.Messages.Count == 0;
                if (leaf && where.Length > 0)
                {
                    if (m.State == CompilerResultState.Error) errors.Add(where + ": " + m.Description);
                    else if (m.State == CompilerResultState.Warning) warnings.Add(where + ": " + m.Description);
                }
                if (!leaf) CollectMessages(m.Messages, where, errors, warnings);
            }
        }

        // ---------- hmi_undo ----------

        public string Conflict(Project project, Dictionary<string, object> step)
        {
            string art = (string)step["art"];
            PlcSoftware plc = PlcExtras.SelectPlc(project, step["plc"] as string);
            ServerInterfaceGroup group = GroupOf(plc);
            string name = (string)step["name"];
            ServerInterface server = FindServer(group, name);
            if (art == "plc_opcua_wiederherstellen")
            {
                return server != null ? "Server-Schnittstelle '" + name + "' gibt es inzwischen wieder." : null;
            }
            if (server == null) return art == "plc_opcua_loeschen" ? null : "Server-Schnittstelle '" + name + "' gibt es nicht mehr.";
            object hash;
            if (!step.TryGetValue("hash", out hash) || hash == null) return null;
            string file = ExportTo(server.Export, name, "_jetzt");
            string current = OpcUaXml.Hash(File.ReadAllText(file, Encoding.UTF8));
            return current == (string)hash ? null : "Server-Schnittstelle '" + name + "' wurde danach noch geaendert.";
        }

        public void Revert(Project project, Dictionary<string, object> step)
        {
            string art = (string)step["art"];
            PlcSoftware plc = PlcExtras.SelectPlc(project, step["plc"] as string);
            ServerInterfaceGroup group = GroupOf(plc);
            string name = (string)step["name"];
            ServerInterface server = FindServer(group, name);
            switch (art)
            {
                case "plc_opcua_loeschen":
                    if (server != null) server.Delete();
                    break;
                case "plc_opcua_zurueck":
                case "plc_opcua_wiederherstellen":
                    {
                        string file = (string)step["datei"];
                        if (!File.Exists(file)) throw new ToolException("Sicherung der Schnittstelle '" + name + "' fehlt: " + file);
                        if (server == null) server = group.ServerInterfaces.Create(name);
                        CrashGuard.Step("OPC UA: Sicherung von " + name + " einspielen");
                        server.Import(new FileInfo(file));
                        object enabled;
                        if (step.TryGetValue("aktiv", out enabled) && enabled is bool) server.Enabled = (bool)enabled;
                        break;
                    }
                default: throw new ToolException("Schritt '" + art + "' ist unbekannt.");
            }
        }
    }

    internal sealed class OpcUaSummary
    {
        public int NodeCount;
        public List<string> Mappings = new List<string>();
    }

    // Reine XML-Arbeit ohne TIA, damit sie offline pruefbar ist (test\Offline-Klassik.ps1).
    internal static class OpcUaXml
    {
        private static readonly HashSet<string> NodeKinds = new HashSet<string>(StringComparer.Ordinal)
        {
            "UAObject", "UAVariable", "UAMethod", "UAObjectType", "UAVariableType", "UADataType", "UAReferenceType", "UAView"
        };

        // Wohlgeformt und eine Server-Schnittstelle (UANodeSet)? null, wenn ja, sonst der Grund.
        internal static string CheckFile(string xml)
        {
            XDocument doc;
            try
            {
                doc = XDocument.Parse(xml);
            }
            catch (Exception ex)
            {
                return "Die Datei ist kein gueltiges XML: " + ex.Message;
            }
            if (doc.Root == null || !doc.Descendants().Any(e => e.Name.LocalName == "UANodeSet"))
            {
                return "Die Datei ist keine OPC-UA-Schnittstelle (kein UANodeSet). Erst mit aktion lesen exportieren und diese Datei aendern.";
            }
            return null;
        }

        // Knoten und die PLC-Variablen, auf die sie zeigen (si:VariableMapping), in Dateireihenfolge.
        internal static OpcUaSummary Summarize(string xml)
        {
            var s = new OpcUaSummary();
            XDocument doc;
            try { doc = XDocument.Parse(xml); }
            catch (Exception) { return s; }
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (XElement e in doc.Descendants())
            {
                if (NodeKinds.Contains(e.Name.LocalName)) s.NodeCount++;
                if (e.Name.LocalName != "VariableMapping") continue;
                string v = (e.Value ?? "").Trim();
                if (v.Length > 0 && seen.Add(v)) s.Mappings.Add(v);
            }
            return s;
        }

        // Fehler nach der Aenderung, die es vorher nicht gab. Gleiche Meldungen zaehlen nach Anzahl.
        internal static List<string> NewErrors(IEnumerable<string> before, IEnumerable<string> after)
        {
            var left = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (string b in before)
            {
                int n;
                left.TryGetValue(b, out n);
                left[b] = n + 1;
            }
            var result = new List<string>();
            foreach (string a in after)
            {
                int n;
                if (left.TryGetValue(a, out n) && n > 0) { left[a] = n - 1; continue; }
                result.Add(a);
            }
            return result;
        }

        // Eine Meldung "<Ort>: <Text>" gehoert zur Schnittstelle, wenn der Ort auf ihren Namen endet (".../Server interfaces/<Name>").
        // Der Ort folgt der Sprache von TIA, darum zaehlt nur das letzte Glied.
        internal static bool ConcernsInterface(string row, string name)
        {
            if (string.IsNullOrEmpty(row) || string.IsNullOrEmpty(name)) return false;
            int colon = row.IndexOf(": ", StringComparison.Ordinal);
            while (colon >= 0)
            {
                string where = row.Substring(0, colon);
                int slash = where.LastIndexOf('/');
                string last = slash >= 0 ? where.Substring(slash + 1) : where;
                if (string.Equals(last, name, StringComparison.OrdinalIgnoreCase)) return true;
                colon = row.IndexOf(": ", colon + 2, StringComparison.Ordinal);
            }
            return false;
        }

        internal static string Hash(string text)
        {
            using (var sha = SHA256.Create())
            {
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(text ?? ""))).Replace("-", "");
            }
        }
    }
}
