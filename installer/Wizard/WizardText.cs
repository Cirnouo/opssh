using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

internal sealed class WizardText
{
    private readonly Dictionary<string, string> strings = new Dictionary<string, string>(StringComparer.Ordinal);
    internal readonly bool Chinese;

    internal WizardText(bool chinese)
    {
        Chinese = chinese;
        using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("opssh.wizard.strings"))
        using (var reader = new StreamReader(stream, Encoding.UTF8))
        {
            string line;
            while ((line = reader.ReadLine()) != null)
            {
                var fields = line.Split('\t');
                if (fields.Length != 3) throw new InvalidDataException("Invalid installer string resource.");
                strings.Add(fields[0], fields[chinese ? 2 : 1]);
            }
        }
    }

    internal string this[string key] { get { return strings[key].Replace("[ProductName]", "opssh"); } }
    internal IEnumerable<string> Keys { get { return strings.Keys; } }
    [DllImport("kernel32.dll")] private static extern ushort GetUserDefaultUILanguage();

    internal static bool WindowsUsesChinese()
    {
        CultureInfo culture;
        try { culture = CultureInfo.GetCultureInfo(GetUserDefaultUILanguage()); }
        catch (CultureNotFoundException) { culture = CultureInfo.CurrentUICulture; }
        while (!String.IsNullOrEmpty(culture.Name))
        {
            if (culture.Name.Equals("zh-Hans", StringComparison.OrdinalIgnoreCase) ||
                culture.Name.Equals("zh-CN", StringComparison.OrdinalIgnoreCase)) return true;
            culture = culture.Parent;
        }
        return false;
    }
}
