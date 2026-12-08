// Werte fuer Parameter von Faceplate- und Widget-Instanzen (HmiFaceplateInterface, HmiCustomControlInterface).
//
// Feldbefund 08.12.2026 (WinCC Unified Basic V21 Update 1):
// 1. Zahlen-Parameter nahm TIA nicht an ("The data type of the value provided does not match with the property datatype"):
//    tia-hmi machte aus jeder JSON-Zahl ein Double, die Schnittstelle erwartet den Typ des Parameters (z. B. Int16, UInt16).
//    Openness wandelt nicht selbst um. Deshalb wird jetzt in den Typ des aktuellen Werts umgewandelt, mit Bereichspruefung.
//    GetAttributeInfos ist hier tabu: Auf Unified Basic beendet es TIA (Befund 26.11.2026).
// 2. Ein Objekt {"de-DE": ...} wurde mit ToString() als "System.Collections.Generic.Dictionary..." geschrieben, die Kontrolle
//    verglich ToString mit ToString und meldete Erfolg. Texte von Faceplate-Parametern gelten nur in der Bearbeitungssprache
//    von TIA (Value ist ein string, kein MultilingualText). Mehrsprachig geht es nur, indem die Bearbeitungssprache je Kultur
//    umgestellt wird; sie wird danach immer zurueckgesetzt.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Siemens.Engineering;

namespace Herzog.TiaHmi
{
    internal static class FaceplateParams
    {
        // SPS-Namen zu den .NET-Typen, damit die Fehlermeldung zur Faceplate-Schnittstelle in TIA passt.
        private static readonly Dictionary<Type, string> PlcNames = new Dictionary<Type, string>
        {
            { typeof(sbyte), "SInt" }, { typeof(byte), "USInt/Byte" }, { typeof(short), "Int" }, { typeof(ushort), "UInt/Word" },
            { typeof(int), "DInt" }, { typeof(uint), "UDInt/DWord" }, { typeof(long), "LInt" }, { typeof(ulong), "ULInt/LWord" },
            { typeof(float), "Real" }, { typeof(double), "LReal" }, { typeof(decimal), "Decimal" }, { typeof(bool), "Bool" }, { typeof(string), "String" }
        };

        private static readonly Type[] Integral = { typeof(sbyte), typeof(byte), typeof(short), typeof(ushort), typeof(int), typeof(uint), typeof(long), typeof(ulong) };

        internal static string TypeName(Type t)
        {
            if (t == null) return "unbekannt";
            string plc;
            return PlcNames.TryGetValue(t, out plc) ? t.Name + " (" + plc + ")" : t.Name;
        }

        internal static bool IsNumber(object v)
        {
            return v is sbyte || v is byte || v is short || v is ushort || v is int || v is uint || v is long || v is ulong || v is float || v is double || v is decimal;
        }

        // Texte eines Faceplate-Parameters liest TIA als <?xml ...><ProjectText ...><body><p>..</p></body></ProjectText>.
        internal static bool LooksLikeText(object value)
        {
            var s = value as string;
            return s != null && s.IndexOf("ProjectText", StringComparison.Ordinal) >= 0;
        }

        // Den Wert aus dem Aufruf in den Typ des Parameters bringen. current = aktueller Wert (bestimmt den Typ), what = "Objekt.Parameter".
        // Wirft ToolException mit erwartetem Typ, wenn es nicht geht. current null verraet keinen Typ: Zahlen dann als Double wie bis 0.9.1.
        internal static object Convert(object current, object wert, string what)
        {
            if (wert is Dictionary<string, object>)
            {
                throw new ToolException(what + ": Ein Objekt als wert geht nur bei Text-Parametern von Faceplates ({\"de-DE\": \"...\", \"en-GB\": \"...\"}). " +
                    "Dieser Parameter ist " + TypeName(current == null ? null : current.GetType()) + ".");
            }
            if (wert is object[] || wert is System.Collections.ArrayList)
            {
                throw new ToolException(what + ": Eine Liste als wert nimmt der Parameter nicht an. Erwartet: " + TypeName(current == null ? null : current.GetType()) + ".");
            }
            if (current == null)
            {
                if (wert is int || wert is long || wert is decimal) return System.Convert.ToDouble(wert, CultureInfo.InvariantCulture);
                return wert;
            }
            Type target = current.GetType();
            if (target == typeof(string))
            {
                if (wert is bool) return (bool)wert ? "true" : "false";
                return System.Convert.ToString(wert, CultureInfo.InvariantCulture);
            }
            if (target == typeof(bool)) return ToBool(wert, what);
            if (target.IsEnum) return ToEnum(target, wert, what);
            if (IsNumber(current)) return ToNumber(target, wert, what);
            return wert;
        }

        private static object ToBool(object wert, string what)
        {
            if (wert is bool) return wert;
            var s = wert as string;
            if (s != null)
            {
                string t = s.Trim().ToLowerInvariant();
                if (t == "true" || t == "1" || t == "wahr") return true;
                if (t == "false" || t == "0" || t == "falsch") return false;
            }
            else if (IsNumber(wert))
            {
                decimal d = System.Convert.ToDecimal(wert, CultureInfo.InvariantCulture);
                if (d == 0) return false;
                if (d == 1) return true;
            }
            throw new ToolException(what + ": erwartet " + TypeName(typeof(bool)) + " (true oder false), bekommen: " + Show(wert) + ".");
        }

        private static object ToEnum(Type target, object wert, string what)
        {
            string s = System.Convert.ToString(wert, CultureInfo.InvariantCulture);
            foreach (string n in Enum.GetNames(target))
            {
                if (string.Equals(n, s, StringComparison.OrdinalIgnoreCase)) return Enum.Parse(target, n);
            }
            if (IsNumber(wert)) return Enum.ToObject(target, System.Convert.ToInt64(wert, CultureInfo.InvariantCulture));
            throw new ToolException(what + ": erwartet einen Wert aus " + target.Name + " (" + string.Join(", ", Enum.GetNames(target)) + "), bekommen: " + Show(wert) + ".");
        }

        private static object ToNumber(Type target, object wert, string what)
        {
            decimal number;
            if (!TryDecimal(wert, out number))
            {
                throw new ToolException(what + ": erwartet eine Zahl vom Typ " + TypeName(target) + Range(target) + ", bekommen: " + Show(wert) + ".");
            }
            if (Integral.Contains(target) && number != decimal.Truncate(number))
            {
                throw new ToolException(what + ": erwartet eine Ganzzahl vom Typ " + TypeName(target) + Range(target) + ", bekommen: " + Show(wert) + ".");
            }
            try
            {
                if (target == typeof(float)) return (float)number;
                if (target == typeof(double)) return (double)number;
                return System.Convert.ChangeType(number, target, CultureInfo.InvariantCulture);
            }
            catch (OverflowException)
            {
                throw new ToolException(what + ": " + Show(wert) + " liegt ausserhalb von " + TypeName(target) + Range(target) + ".");
            }
        }

        // Zahl aus JSON (int, long, decimal, double) oder Text ("3", "2.5"; ein Komma als Dezimalzeichen geht auch).
        internal static bool TryDecimal(object wert, out decimal number)
        {
            number = 0;
            if (wert == null || wert is bool) return false;
            if (IsNumber(wert))
            {
                try
                {
                    number = System.Convert.ToDecimal(wert, CultureInfo.InvariantCulture);
                    return true;
                }
                catch (OverflowException)
                {
                    return false;
                }
            }
            var s = wert as string;
            if (s == null) return false;
            s = s.Trim();
            if (s.IndexOf(',') >= 0 && s.IndexOf('.') < 0) s = s.Replace(',', '.');
            return decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out number);
        }

        internal static string Range(Type t)
        {
            if (!Integral.Contains(t)) return "";
            object min = t.GetField("MinValue").GetValue(null), max = t.GetField("MaxValue").GetValue(null);
            return ", " + System.Convert.ToString(min, CultureInfo.InvariantCulture) + " bis " + System.Convert.ToString(max, CultureInfo.InvariantCulture);
        }

        internal static string Show(object wert)
        {
            if (wert == null) return "nichts";
            if (wert is string) return "\"" + wert + "\" (Text)";
            if (wert is bool) return ((bool)wert ? "true" : "false");
            return System.Convert.ToString(wert, CultureInfo.InvariantCulture);
        }

        // Fuer "geaendert": {"de-DE": "A", "en-GB": "B"} lesbar statt Typname.
        internal static string Describe(object wert)
        {
            var map = wert as Dictionary<string, object>;
            if (map != null) return "{" + string.Join(", ", map.Select(kv => kv.Key + ": " + System.Convert.ToString(kv.Value, CultureInfo.InvariantCulture))) + "}";
            return System.Convert.ToString(wert, CultureInfo.InvariantCulture);
        }

        // Den Wert setzen, liefert den gesetzten Wert. Kein zweiter Versuch mit anderem Typ: Ein abgefangener Openness-Fehler in der
        // Transaktion verhindert den Commit (Punkt 39), darum wird vorher umgewandelt und bei einem Fehler sofort abgebrochen.
        internal static object Apply(object parameter, object wert, string what)
        {
            object current = UnifiedProps.Member(parameter, "Value");
            object value = Convert(current, wert, what);
            try
            {
                parameter.GetType().GetProperty("Value").SetValue(parameter, value, null);
                return value;
            }
            catch (Exception ex)
            {
                if (CrashGuard.IsTiaGone(ex, 0)) throw;
                throw new ToolException(what + ": TIA nimmt " + Show(wert) + " nicht an (" + UnifiedProps.Innermost(ex) + "). Datentyp des Parameters: " +
                    TypeName(current == null ? null : current.GetType()) + ".");
            }
        }

        // ---------- Mehrsprachige Texte ueber die Bearbeitungssprache ----------

        // Das Projekt zu einem Objekt im Projektbaum (Parent bis hinauf). null, wenn keins gefunden.
        internal static Project ProjectOf(object obj)
        {
            object cur = obj;
            for (int i = 0; i < 40 && cur != null; i++)
            {
                var p = cur as Project;
                if (p != null) return p;
                var eo = cur as IEngineeringObject;
                if (eo == null) return null;
                cur = eo.Parent;
            }
            return null;
        }

        // Fuehrt read je aktiver Projektsprache aus, mit dieser Sprache als Bearbeitungssprache. Die Bearbeitungssprache steht danach
        // wieder wie vorher, auch bei einem Fehler. Die aktuelle Bearbeitungssprache kommt zuerst (ohne Umstellen).
        internal static void ForEachLanguage(Project project, IEnumerable<Language> languages, Action<Language> action)
        {
            LanguageSettings settings = project.LanguageSettings;
            Language before = settings.EditingLanguage;
            string beforeName = before.Culture.Name;
            List<Language> list = languages.ToList();
            foreach (Language l in list.Where(l => l.Culture.Name == beforeName)) action(l);
            bool switched = false;
            try
            {
                foreach (Language l in list.Where(l => l.Culture.Name != beforeName))
                {
                    settings.EditingLanguage = l;
                    switched = true;
                    action(l);
                }
            }
            finally
            {
                if (switched) settings.EditingLanguage = before;
            }
        }

        // Klartext je Kultur fuer mehrere Faceplate-Parameter, mit nur einer Umstellung je Sprache. Leere Texte fehlen.
        internal static List<Dictionary<string, object>> ReadTexts(Project project, IList<object> parameters)
        {
            var result = parameters.Select(p => new Dictionary<string, object>()).ToList();
            ForEachLanguage(project, project.LanguageSettings.ActiveLanguages, l =>
            {
                for (int i = 0; i < parameters.Count; i++)
                {
                    string plain = Plain(UnifiedProps.Member(parameters[i], "Value"));
                    if (!string.IsNullOrEmpty(plain)) result[i][l.Culture.Name] = plain;
                }
            });
            return result;
        }

        // Klartext je Kultur (fuer hmi_undo), nur fuer die angegebenen Sprachen. Leere Texte bleiben drin, damit das Zuruecknehmen sie wieder leert.
        internal static Dictionary<string, object> CaptureTexts(Project project, object parameter, IEnumerable<Language> languages)
        {
            var result = new Dictionary<string, object>();
            ForEachLanguage(project, languages, l =>
            {
                result[l.Culture.Name] = Plain(UnifiedProps.Member(parameter, "Value")) ?? "";
            });
            return result;
        }

        // Aktive Projektsprachen nach Kultur.
        internal static Dictionary<string, Language> Languages(Project project)
        {
            var result = new Dictionary<string, Language>(StringComparer.OrdinalIgnoreCase);
            foreach (Language l in project.LanguageSettings.ActiveLanguages) result[l.Culture.Name] = l;
            return result;
        }

        // Texte je Kultur schreiben. texts: Kultur -> Text. languages: aktive Projektsprachen (Run.Languages). raw: aus einer Sicherung (hmi_undo), ohne Zeilenpruefung.
        internal static void WriteTexts(Project project, object parameter, Dictionary<string, Language> languages, Dictionary<string, object> texts, string what, bool raw)
        {
            var targets = new List<Language>();
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in texts)
            {
                Language lang;
                if (!languages.TryGetValue(kv.Key, out lang)) throw new ToolException(what + ": Sprache '" + kv.Key + "' ist keine aktive Projektsprache. Vorhanden: " + string.Join(", ", languages.Keys) + ".");
                string v = kv.Value as string;
                if (v == null) throw new ToolException(what + ": Text fuer " + kv.Key + " fehlt oder ist kein Text.");
                if (!raw && (v.IndexOf('\n') >= 0 || v.IndexOf('\r') >= 0)) throw new ToolException(what + ": Mehrzeilige Texte nimmt TIA bei Unified ueber Openness nicht an.");
                targets.Add(lang);
                values[lang.Culture.Name] = v;
            }
            var property = parameter.GetType().GetProperty("Value");
            ForEachLanguage(project, targets, l =>
            {
                try
                {
                    property.SetValue(parameter, values[l.Culture.Name], null);
                }
                catch (Exception ex)
                {
                    if (CrashGuard.IsTiaGone(ex, 0)) throw;
                    throw new ToolException(what + " (" + l.Culture.Name + "): TIA nimmt den Text nicht an (" + UnifiedProps.Innermost(ex) + ").");
                }
            });
        }

        // Ein Text in einer Kultur, zum Ruecklesen nach dem Schreiben.
        internal static object ReadText(Project project, object parameter, Language language)
        {
            object value = null;
            ForEachLanguage(project, new[] { language }, l => { value = UnifiedProps.Member(parameter, "Value"); });
            return value;
        }

        internal static string Plain(object value)
        {
            var s = value as string;
            if (s == null) return null;
            return s.IndexOf('<') >= 0 ? Unified.PlainText(s).Trim() : s;
        }
    }
}
