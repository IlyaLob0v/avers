@echo off
setlocal DisableDelayedExpansion
chcp 65001 >nul
if "%~1"=="" goto help
set "PY=%USERPROFILE%\.cache\codex-runtimes\codex-primary-runtime\dependencies\python\python.exe"
if exist "%PY%" goto bundled
set "PY=%SystemRoot%\py.exe"
if not exist "%PY%" set "PY=%LocalAppData%\Programs\Python\Launcher\py.exe"
if not exist "%PY%" goto missing
"%PY%" -3 -I -B -X utf8 "%~dp0inventory.py" "%~f1\."
goto done
:bundled
"%PY%" -I -B -X utf8 "%~dp0inventory.py" "%~f1\."
:done
set "rc=%errorlevel%"
pause
exit /b %rc%
:help
echo Перетащите одну папку с копией реестров на CHECK.cmd.
pause
exit /b 1
:missing
echo Нужен Python 3.10 или новее с Python Launcher.
pause
exit /b 1
