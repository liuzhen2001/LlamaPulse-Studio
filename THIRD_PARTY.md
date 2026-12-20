# Third-Party Notices

LlamaPulse Studio distributes or integrates the following third-party components.

## Microsoft Edge WebView2 SDK

The repository includes the following redistributable binaries from the official NuGet package `Microsoft.Web.WebView2` (`1.0.4370.26`):

| File | Version | Size (bytes) | SHA-256 |
| :--- | :--- | ---: | :--- |
| `Microsoft.Web.WebView2.Core.dll` | `1.0.4370.26` | 703328 | `43319abb99f77a74cc7e05c987e8e3dc9029bfd95bb2bbb9eef61c4976998313` |
| `Microsoft.Web.WebView2.WinForms.dll` | `1.0.4370.26` | 38752 | `ad7fa76950f997368c17e8cc83cbaa2e75f8f9b4e66ad793ced7db82cb66caec` |
| `WebView2Loader.dll` | `1.0.4370.26` | 195424 | `37996d81f0f3a13e93549f74f722fce25d70b00e93e4a470c34b75d7231bfd1d` |

- Source: https://www.nuget.org/packages/Microsoft.Web.WebView2/
- License: Microsoft WebView2 SDK License — https://aka.ms/webview2license

## llama.cpp

`llama.cpp` binaries (`llama-server.exe` and runtime libraries) are **not** bundled inside the repository or installer. When requested by the user, LlamaPulse Studio downloads official Windows builds directly from GitHub Releases and verifies their SHA-256 digest before extraction.

- Source: https://github.com/ggml-org/llama.cpp/releases
- License: MIT License — https://github.com/ggml-org/llama.cpp/blob/master/LICENSE
