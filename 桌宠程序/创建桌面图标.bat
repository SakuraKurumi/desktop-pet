@echo off
setlocal
set "DIR=%~dp0"
set "EXE=%DIR%DesktopPet.exe"
set "ICO=%DIR%桌宠.ico"
set "PS=%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"

rem 在桌面上创建「大肥鱼」快捷方式：双击打开桌宠，开着的时候再双击就关闭，不用进这个文件夹找。
rem 双击运行一次即可（由其它脚本或工具自动调用时带 nopause 参数，结尾不停顿）。

if not exist "%PS%" (
    echo [错误] 没有找到 Windows 自带的 PowerShell，无法创建快捷方式。
    if /i not "%~1"=="nopause" pause
    exit /b 1
)

rem 还没有 exe（从没编译过）：先自动编译
if not exist "%EXE%" (
    echo 还没有 DesktopPet.exe，先自动编译...
    call "%DIR%编译桌宠.bat" nopause
)
if not exist "%EXE%" (
    echo [失败] 没有生成 DesktopPet.exe，无法创建快捷方式。请先运行「编译桌宠.bat」，看它报什么错。
    if /i not "%~1"=="nopause" pause
    exit /b 1
)

"%PS%" -NoProfile -ExecutionPolicy Bypass -Command "$s = New-Object -ComObject WScript.Shell; $d = $s.SpecialFolders('Desktop'); $p = Join-Path $d '大肥鱼.lnk'; $l = $s.CreateShortcut($p); $l.TargetPath = '%EXE%'; $l.WorkingDirectory = '%DIR%'; $l.Description = '大肥鱼'; if (Test-Path -LiteralPath '%ICO%') { $l.IconLocation = '%ICO%,0' }; $l.Save(); if (Test-Path -LiteralPath $p) { exit 0 } else { exit 1 }"
if errorlevel 1 (
    echo [失败] 创建桌面快捷方式没有成功。可以把上面的内容截图发给程序作者。
    if /i not "%~1"=="nopause" pause
    exit /b 1
)

echo.
echo [成功] 桌面上已经有「大肥鱼」图标了：双击打开桌宠，开着的时候再双击就关闭。
if /i not "%~1"=="nopause" pause
exit /b 0
