@echo off
setlocal
set "DIR=%~dp0"
set "EXE=%DIR%DesktopPet.exe"

rem 第一次运行时 exe 还不存在：自动调用同一文件夹里的编译脚本（带 nopause 参数）
if not exist "%EXE%" (
    echo 首次运行，正在自动编译桌宠程序，请稍候...
    for %%f in ("%DIR%*.bat") do if /i not "%%~nxf"=="%~nx0" call "%%~f" nopause
    if not exist "%EXE%" (
        echo.
        echo [失败] 没有生成 DesktopPet.exe，请查看上方提示。
        pause
        exit /b 1
    )
)

start "" "%EXE%"
exit /b 0
