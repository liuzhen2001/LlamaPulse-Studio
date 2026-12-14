@echo off
setlocal
set "DIR=%~dp0"
if "%DIR:~-1%"=="\" set "DIR=%DIR:~0,-1%"

C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /platform:x64 /target:winexe /optimize+ ^
  /win32icon:"%DIR%\app.ico" ^
  /out:"%DIR%\LlamaPulse.exe" ^
  /resource:"%DIR%\public\index.html",index.html ^
  /resource:"%DIR%\public\styles.css",styles.css ^
  /resource:"%DIR%\public\app.js",app.js ^
  /r:System.Windows.Forms.dll,System.Drawing.dll,System.Web.Extensions.dll,System.Net.Http.dll,System.IO.Compression.dll,System.IO.Compression.FileSystem.dll,System.Management.dll,System.Xml.dll,"%DIR%\Microsoft.Web.WebView2.Core.dll","%DIR%\Microsoft.Web.WebView2.WinForms.dll" ^
  "%DIR%\native\ModelsAndStore.cs" "%DIR%\native\SystemAndFiles.cs" "%DIR%\native\LlamaEngine.cs" "%DIR%\native\EngineDownloader.cs" "%DIR%\native\WebSearchService.cs" "%DIR%\native\BackendServer.cs" "%DIR%\native\Program.cs"

if errorlevel 1 (
  echo Build failed!
  exit /b 1
)
echo Build succeeded: %DIR%\LlamaPulse.exe
