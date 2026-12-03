@echo off
setlocal
set "DIR=%~dp0"

rem 桌宠正在运行时 exe 被占用、无法覆盖，先提示退出（工具写完整路径，避免被同名程序抢走）
"%SystemRoot%\System32\tasklist.exe" /fi "imagename eq DesktopPet.exe" 2>nul | "%SystemRoot%\System32\find.exe" /i "DesktopPet.exe" >nul
if not errorlevel 1 (
    echo [提示] 桌宠正在运行，无法覆盖程序文件。
    echo 请先在角色上点鼠标右键，选择「退出桌宠」，然后再运行本脚本。
    pause
    exit /b 1
)

set "CSC=%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%SystemRoot%\Microsoft.NET\Framework\v4.0.30319\csc.exe"

if not exist "%CSC%" (
    echo [错误] 未找到 Windows 自带的 .NET Framework 编译器 csc.exe。
    echo 请确认系统已安装 .NET Framework 4.5 或更高版本（Windows 10 / 11 一般自带）。
    pause
    exit /b 1
)

set "WPF_DIR=%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\WPF"
if not exist "%WPF_DIR%\PresentationFramework.dll" set "WPF_DIR=%SystemRoot%\Microsoft.NET\Framework\v4.0.30319\WPF"

echo 正在编译桌面宠物程序...
"%CSC%" /nologo /utf8output /codepage:65001 /target:winexe /optimize+ /win32manifest:"%DIR%app.manifest" /out:"%DIR%DesktopPet.exe" /r:"%WPF_DIR%\PresentationCore.dll" /r:"%WPF_DIR%\PresentationFramework.dll" /r:"%WPF_DIR%\WindowsBase.dll" /r:System.Xaml.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll "%DIR%DesktopPet.cs"

if errorlevel 1 (
    echo.
    echo [失败] 编译出错，请查看上方第几行、什么错误。
    pause
    exit /b 1
)

echo.
echo [成功] 已生成 DesktopPet.exe，现在可以双击「启动桌宠.bat」运行。
rem 由「启动桌宠.bat」自动调用时（带 nopause 参数）不停顿，直接继续启动
if /i not "%~1"=="nopause" pause
exit /b 0
