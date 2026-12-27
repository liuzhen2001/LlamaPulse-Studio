@echo off
setlocal
set "DIR=%~dp0"
if "%DIR:~-1%"=="\" set "DIR=%DIR:~0,-1%"

call "%DIR%\build-native.bat"
if errorlevel 1 exit /b 1

set "STAGE=%DIR%\.installer_stage"
set "ZIP=%DIR%\payload.zip"
if exist "%STAGE%" rmdir /s /q "%STAGE%"
if exist "%ZIP%" del /f /q "%ZIP%"
mkdir "%STAGE%"
if errorlevel 1 (
  echo Failed to create staging directory
  exit /b 1
)

copy /y "%DIR%\LlamaPulse.exe" "%STAGE%\" >nul
if errorlevel 1 goto copy_fail
copy /y "%DIR%\Microsoft.Web.WebView2.Core.dll" "%STAGE%\" >nul
if errorlevel 1 goto copy_fail
copy /y "%DIR%\Microsoft.Web.WebView2.WinForms.dll" "%STAGE%\" >nul
if errorlevel 1 goto copy_fail
copy /y "%DIR%\WebView2Loader.dll" "%STAGE%\" >nul
if errorlevel 1 goto copy_fail
copy /y "%DIR%\app.ico" "%STAGE%\" >nul
if errorlevel 1 goto copy_fail

set "LP_STAGE=%STAGE%"
set "LP_ZIP=%ZIP%"
powershell -NoProfile -Command "Add-Type -AssemblyName System.IO.Compression.FileSystem; [System.IO.Compression.ZipFile]::CreateFromDirectory($env:LP_STAGE, $env:LP_ZIP, [System.IO.Compression.CompressionLevel]::Optimal, $false)"
if errorlevel 1 (
  echo Failed to create payload.zip
  rmdir /s /q "%STAGE%"
  exit /b 1
)

C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /platform:x64 /target:winexe /optimize+ ^
  /win32icon:"%DIR%\app.ico" ^
  /win32manifest:"%DIR%\native\app.manifest" ^
  /out:"%DIR%\LlamaPulse-Setup.exe" ^
  /resource:"%ZIP%",payload.zip ^
  /r:System.Windows.Forms.dll,System.Drawing.dll,System.IO.Compression.dll,System.IO.Compression.FileSystem.dll ^
  "%DIR%\native\SetupAssemblyInfo.cs" "%DIR%\native\SetupProgram.cs"

set "RC=%errorlevel%"
rmdir /s /q "%STAGE%"
if exist "%ZIP%" del /f /q "%ZIP%"

if not "%RC%"=="0" (
  echo Setup build failed!
  exit /b 1
)

echo Built installer: %DIR%\LlamaPulse-Setup.exe
if exist "%DIR%\LlamaPulse-Setup.exe.sha256" del /f /q "%DIR%\LlamaPulse-Setup.exe.sha256"
powershell -NoProfile -Command "$f = $env:DIR + '\LlamaPulse-Setup.exe'; $h = (Get-FileHash -Algorithm SHA256 -LiteralPath $f).Hash.ToLower(); if (-not $h) { exit 1 }; $s = (Get-Item -LiteralPath $f).Length; Write-Host ('Size: ' + $s + ' bytes  SHA256: ' + $h); ($h + '  LlamaPulse-Setup.exe') | Set-Content -LiteralPath ($f + '.sha256') -Encoding ASCII"
if errorlevel 1 (
  echo Failed to generate SHA-256 checksum!
  exit /b 1
)
exit /b 0

:copy_fail
echo Failed to copy build artifact into staging directory!
if exist "%STAGE%" rmdir /s /q "%STAGE%"
exit /b 1
