@echo off
setlocal
chcp 65001 >nul
cd /d "%~dp0" || exit /b 1
set "PY=%USERPROFILE%\.cache\codex-runtimes\codex-primary-runtime\dependencies\python\python.exe"
if exist "%PY%" goto bundled
set "PY=%SystemRoot%\py.exe"
if not exist "%PY%" set "PY=%LocalAppData%\Programs\Python\Launcher\py.exe"
if not exist "%PY%" goto missing
"%PY%" -3 -I -X utf8 db\stand\rehearse.py verify package
goto result
:bundled
"%PY%" -I -X utf8 db\stand\rehearse.py verify package
:result
if errorlevel 1 goto failed
echo OK. Проверены только файлы. База не изменялась.
pause
exit /b 0
:missing
echo Нет Python 3. Обратитесь к администратору.
:failed
echo СТОП. Не запускайте импорт.
pause
exit /b 1
