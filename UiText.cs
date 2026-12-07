using System.Globalization;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Markup;

namespace MomentumTray
{
    internal sealed class UiText
    {
        public readonly string Language;
        public readonly ResourceDictionary Resources;

        public UiText(CultureInfo uiCulture)
        {
            Language = uiCulture.TwoLetterISOLanguageName == "es" ? "es" : "en";
            string resourceName = "MomentumTray.Strings." + Language + ".xaml";
            using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName))
                Resources = (ResourceDictionary)XamlReader.Load(stream);
        }

        public string this[string name] { get { return (string)Resources["Ui_" + name]; } }

        public string Format(string name, params object[] values)
        {
            return string.Format(CultureInfo.CurrentCulture, this[name], values);
        }
    }
}
