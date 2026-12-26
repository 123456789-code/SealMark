using System.Windows;

namespace SealMark.Studio;

public partial class App : Application {
	public static void ApplyTheme(bool is_dark) {
		var merged = Current.Resources.MergedDictionaries;
		string source = is_dark ? "Themes/DarkTheme.xaml" : "Themes/LightTheme.xaml";
		var next = new ResourceDictionary { Source = new Uri(source, UriKind.Relative) };
		if (merged.Count > 0) {
			merged[0] = next;
		}
		else {
			merged.Add(next);
		}
	}
}
