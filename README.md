# SealMark

SealMark 用 ML-DSA-65 为 PDF 和元数据签名，将 IMSL-v1 载荷分散写入印章 RGB 的最低位。公钥独立分发。浏览器验签页可以从本地文件打开，无须安装 .NET、联网或启动服务器。

## 桌面工作台（SealMark.Studio）

Windows 10/11 原生纯 C# WPF 桌面工作台（调用系统内置 WinRT `Windows.Data.Pdf.PdfDocument` 渲染真实 PDF 页面，零第三方 PDF 库），直接复用 `SealMark.Core`：

```powershell
.\SealMark.Studio\bin\Release\net10.0-windows10.0.19041.0\SealMark.Studio.exe
```

- **盖章与签发**：拖入任意 PDF 即可实时预览每一页；支持**直接盖章（Stamp）**——鼠标直接按住印章拖动定位、滚轮调大小、滑块或精确数值输入框调尺寸/倾角/X-Y 毫米坐标，支持**每页居中浅水印**（可调不透明度、尺寸与倾角并实时叠加预览，与正式印章共用同一无损图像对象且受全文件 `SHA3-512` 签名保护），也支持自动检测 PDF 中已有无损印章并切换**原位隐写（Sign）**。
- **公钥验真台**：拖入 PDF 自动按 `kid` 匹配可信公钥库完成 `ML-DSA-65` + `SHA3-512` 验真，并还原显示从 PDF 扫描提取出的印章图像。
- **密钥与印章库**：一键生成 `ML-DSA-65` 密钥对、复制公钥、管理可信公钥库、设置默认印章（支持 `.png` 与 `.svg` 自动 640×640 无损超采样缓存）；采用纯便携模式，配置与缓存仅保存在可执行文件同级的 `data/` 目录，不写入 `%USERPROFILE%` 或注册表，也不做隐式路径自动探测。

## 快速开始

需要支持 net10.0 的 .NET SDK 与运行时。测试另需支持 ML-DSA-65 的 Node.js，已在 v24.19.0 / OpenSSL 3.5.7 下验证。项目没有外部 NuGet、npm 或 CDN 依赖。

```powershell
dotnet build SealMark.sln -c Release
dotnet run --project tests/SealMark.Tests/SealMark.Tests.csproj -c Release
node tests/SealMark.Tests/cli.mjs
$cli = '.\SealMark.Cli\bin\Release\net10.0\SealMark.Cli.dll'
dotnet $cli keygen --out .\keys --alg ml-dsa-65
dotnet $cli stamp --pdf report.pdf --seal seal.png --key .\keys\private_key.pem --out stamped.pdf --issuer "示例机构" --doc-id "R-001" --doc-type report --claim "department=质量部"
dotnet $cli verify --pdf stamped.pdf --pub .\keys\public_key.pem
dotnet $cli inspect --pdf stamped.pdf
```

如果本机禁止 MSBuild 进程通信，可以在有编译权限的终端中使用 `dotnet build SealMark.sln -c Release --disable-build-servers -m:1 -p:UseSharedCompilation=false`，再用 `dotnet run --project tests/SealMark.Tests/SealMark.Tests.csproj -c Release --no-build`。

### 已有印章的 PDF

```powershell
dotnet $cli sign --pdf report-with-seal.pdf --key .\keys\private_key.pem --out signed.pdf --doc-type report --issuer "示例机构" --claim "batch=12" --claim "site=上海"
dotnet $cli verify --pdf signed.pdf --trust-dir .\trusted
```

- `sign` 保持原有印章位置。默认在原目录生成 `<文件名>.signed.pdf`，显式指定相同路径时自检通过后替换。候选为 8 位 Flate RGB 图像，优先带透明蒙版、正方形、面积大、对象号小的图像。多个候选时建议用 `--image-object 59` 明确指定对象号。程序不会判断图案的真实身份或检查它是否被页面其他内容遮挡。
- `stamp` 使用 8 位非交错 RGBA PNG，默认最后一页，宽 34 mm，保持宽高比，右边距 15 mm，下边距 18 mm，绕中心逆时针旋转 −6°。可设置 `--page last|N`（从 1 开始）、`--size-mm`、`--margin-right-mm`、`--margin-bottom-mm`、`--angle-deg`。用 `--x-mm` 或 `--y-mm` 覆盖对应边距，坐标从旋转后可见页面左下角起算，定位印章旋转前外框的左下角。不会自动调整越界位置。可选启用每页浅水印：`--watermark true`、`--watermark-opacity`（默认 `0.06`）、`--watermark-size-mm`（默认 `85`）、`--watermark-angle-deg`（默认 `-18`），以正片叠底（`/BM /Multiply`）复用同一隐写印章对象绘制于每页中心，同样纳入规范哈希与签名保护。
- 两种方式均接受 `--doc-id`、`--doc-type`、`--issuer` 和可重复的 `--claim k=v`。默认编号为随机 UUID、类型为 `pdf`、签发方为空，签发时间取本机 UTC。请以可信公钥和独立登记的机构信息核对签发方。时间为签名者声明，无外部时间戳背书。
- `verify` 使用一个 SPKI 公钥或一个目录下的多个公钥 PEM，按 kid 匹配。退出码 0 表示验证成功，1 表示无效或缺少匹配公钥，2 表示参数、文件或执行错误。`inspect` 只做结构检查和载荷提取，其显示的声明未经认证。

### 本地浏览器

打开 [SealVerifier.html](SealMark.Verifier/SealVerifier.html)。用「导入（Import）」选择多个公钥，或用「粘贴（Paste）」一次粘贴多个 PUBLIC KEY 块。将 PDF 拖入文件区，也可点「选择 PDF（Select PDF）」。绿色结果说明签名与已导入公钥匹配。公钥变更后会重新检查当前文件。

浏览器需支持 Web Worker、`DecompressionStream("deflate")` 和 Canvas。公钥及主题偏好保存在当前浏览器的 localStorage 中。浏览器对本地文件的存储策略可能不同，禁用存储时仅在当前页面会话有效。请从可信渠道获取验签页和公钥，保护浏览器配置，勿粘贴私钥。

## C# 集成与 NuGet 打包

`SealMark.Core` 目标为 `.NET 10`，零第三方 NuGet 依赖，开启 `IsAotCompatible` 并关闭基于反射的 JSON 序列化（使用手写编码与 `JsonDocument`）。签名、哈希和验签均为纯托管实现，无操作系统 ML-DSA 提供程序依赖。

可直接通过项目引用或打包为 NuGet 包（`.nupkg` + `.snupkg`）供其他项目接入：

```powershell
dotnet pack SealMark.Core/SealMark.Core.csproj -c Release -o ./nupkg
```

```csharp
using SealMark.Core;
using SealMark.Core.Crypto;
using SealMark.Core.Pdf;

using var key = MlDsa65.ImportPrivatePem(File.ReadAllText("private_key.pem"));
var trust = new TrustStore();
trust.AddPem(File.ReadAllText("public_key.pem"));
var meta = new SealMetadata("R-001", "report", "示例机构", DateTime.UtcNow.ToString("O"),
	new Dictionary<string, string> { ["batch"] = "12" });
var engine = new SealEngine();
byte[] result = engine.StampPdf(File.ReadAllBytes("report.pdf"), File.ReadAllBytes("seal.png"),
	key, meta, new StampOptions { Page = 1, Xmm = 120, Ymm = 25 });
var verdict = engine.VerifyPdf(result, trust);
if (!verdict.Valid) {
	throw new InvalidDataException(verdict.Reason);
}
File.WriteAllBytes("stamped.pdf", result);
```

已有印章时调用 `engine.SignInPlace(pdf, key, meta)`。两个 API 都返回新字节数组。可向 `SealEngine` 注入 `IStegoCodec`，自定义实现须保留高七位和蒙版，并与提取端约定相同算法。随附 HTML 只识别默认算法。

## 兼容性与安全边界

- 支持经典 xref、交叉引用流、混合引用、压缩对象和输入文件已有的修订链。签章重写为单一经典 xref。保留普通对象和内容流，不做页面栅格化。输入中原有的字节范围签名、线性化和修订历史不会保留其原有效力。请保留原件。
- 使用未加密、格式完整的 PDF。结构流需无过滤或使用 Flate，支持常用 8 位 PNG/TIFF 预测器。普通页面内容、字体及非目标图像的流按原字节复制。原位模式支持 DeviceRGB、三通道 ICCBased、CalRGB 和同尺寸的标准 8 位灰度 SMask。带 Matte 或自定义 Decode 的蒙版、超出实现范围的过滤器等会报错。没有实现密码解锁、损坏文件修复或通用 PDF 阅读器。
- 建议使用 640 × 640 像素的透明印章。每通道改变量至多 1，采用伪随机无放回抽样。肉眼可见性和局部相邻的概率取决于素材，隐写不提供保密性。载荷以外的图像最低位、等价的印章 Flate 编码不属于规范摘要。修改文件内容、重排对象、导出优化、重新打印或追加更新通常会使签名失效。
- 私钥 PEM 未加密。请限制文件读取权限，隔离签名环境，独立分发公钥。kid 仅用于查找。签名不对 PDF 内的脚本或链接提供安全担保，验签页只解析字节和图像。项目没有实现证书链、吊销列表或受信任时间服务。
- 互操作、回归测试和独立引擎交叉检查提供实现一致性证据。项目未经第三方安全审计或 FIPS 模块认证，未证明托管运行时的恒定时间执行。部署前应审计密钥管理和实现。

[协议说明](docs/PROTOCOL.md) 给出了签名消息、散列、位序、规范化和安全依据。测试生成经典表、含压缩页面的交叉引用流、RGBA 印章与篡改样本。本机指定的真实 Skia PDF 存在时也会只读测试它。测试时的私钥和样本只写入测试输出的临时子目录，结束后清理。
