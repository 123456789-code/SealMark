using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using SealMark.Core;
using SealMark.Core.Crypto;

namespace SealMark.Studio.Services;

public sealed class TrustedKeyEntry {
	public string Label { get; set; } = "";
	public string Kid { get; set; } = "";
	public string PublicPem { get; set; } = "";
	public string SourcePath { get; set; } = "";
}

public sealed class StudioSettings {
	public bool IsDarkTheme { get; set; } = true;
	public string DefaultPrivateKeyPath { get; set; } = "";
	public string DefaultSealPath { get; set; } = "";
	public string DefaultIssuer { get; set; } = "";
	public string DefaultDocType { get; set; } = "document";
	public double DefaultSizeMm { get; set; } = 34;
	public double DefaultAngleDeg { get; set; } = -6;
	public bool DefaultWatermarkEnabled { get; set; } = true;
	public double DefaultWatermarkOpacity { get; set; } = 0.06;
	public double DefaultWatermarkSizeMm { get; set; } = 85;
	public double DefaultWatermarkAngleDeg { get; set; } = -18;
	public List<TrustedKeyEntry> TrustedKeys { get; set; } = [];

	private static readonly JsonSerializerOptions JsonOptions = new() {
		WriteIndented = true,
		Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
	};

	/// <summary>
	/// 便携模式数据目录：固定位于程序可执行文件同级的 data 目录，不读写用户主目录或注册表。
	/// </summary>
	public static string SettingsDir() {
		string dir = Path.Combine(AppContext.BaseDirectory, "data");
		Directory.CreateDirectory(dir);
		return dir;
	}

	public static string SettingsFilePath() {
		return Path.Combine(SettingsDir(), "studio.json");
	}

	public static StudioSettings Load() {
		string path = SettingsFilePath();
		if (!File.Exists(path)) {
			return new StudioSettings();
		}
		try {
			return JsonSerializer.Deserialize<StudioSettings>(File.ReadAllText(path, Encoding.UTF8), JsonOptions)
				?? new StudioSettings();
		}
		catch {
			return new StudioSettings();
		}
	}

	public void Save() {
		string json = JsonSerializer.Serialize(this, JsonOptions);
		File.WriteAllText(SettingsFilePath(), $"{json.ReplaceLineEndings("\r\n")}\r\n", Encoding.UTF8);
	}

	public TrustStore BuildTrustStore() {
		var store = new TrustStore();
		foreach (TrustedKeyEntry item in TrustedKeys) {
			if (string.IsNullOrWhiteSpace(item.PublicPem)) {
				continue;
			}
			try {
				store.AddPem(item.PublicPem);
			}
			catch {
				// 忽略损坏条目
			}
		}

		// 若用户已显式配置默认私钥，也将其公钥纳入当前会话信任库便于签发后自验
		if (!string.IsNullOrWhiteSpace(DefaultPrivateKeyPath) && File.Exists(DefaultPrivateKeyPath)) {
			try {
				using var key = MlDsa65.ImportPrivatePem(File.ReadAllText(DefaultPrivateKeyPath, Encoding.UTF8));
				store.Add(key.PublicKey);
			}
			catch {
				// 忽略无效私钥
			}
		}
		return store;
	}
}
