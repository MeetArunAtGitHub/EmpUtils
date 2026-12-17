using System;
using System.IO;
using System.Text;
using System.Xml;

namespace EmpUtils
{
    internal sealed class ThemePreferenceStore
    {
        private readonly string path;
        internal ThemePreferenceStore(string path) { this.path = path; }
        internal bool LoadDark()
        {
            try
            {
                using (var reader = XmlReader.Create(path, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null }))
                {
                    reader.MoveToContent();
                    if (reader.Name != "Appearance" || reader.GetAttribute("version") != "1") return true;
                    bool dark = !string.Equals(reader.GetAttribute("theme"), "Light", StringComparison.OrdinalIgnoreCase);
                    while (reader.Read()) { }
                    return dark;
                }
            }
            catch (IOException) { return true; }
            catch (UnauthorizedAccessException) { return true; }
            catch (XmlException) { return true; }
        }
        internal void Save(bool dark)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var writer = XmlWriter.Create(temporary, new XmlWriterSettings { Encoding = new UTF8Encoding(false), Indent = true }))
                {
                    writer.WriteStartElement("Appearance"); writer.WriteAttributeString("version", "1");
                    writer.WriteAttributeString("theme", dark ? "Dark" : "Light"); writer.WriteEndElement();
                }
                if (File.Exists(path)) File.Replace(temporary, path, null); else File.Move(temporary, path);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
    }
}
