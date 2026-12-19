@echo off
setlocal EnableExtensions DisableDelayedExpansion
set "CODEVIEW_MODE=quick"
set "CODEVIEW_ROUNDS=1"
set "CODEVIEW_EXIT=1"
if not "%~2"=="" goto usage
if "%~1"=="" goto args_ok
if /i "%~1"=="--full" goto full_args
if /i "%~1"=="--reference-only" goto reference_args
goto usage
:full_args
set "CODEVIEW_MODE=full"
set "CODEVIEW_ROUNDS=3"
goto args_ok
:reference_args
set "CODEVIEW_MODE=reference"
set "CODEVIEW_ROUNDS=1"
:args_ok
pushd "%~dp0"
if errorlevel 1 exit /b 1
where dotnet.exe >nul 2>&1
if errorlevel 1 goto sdk_missing
where py.exe >nul 2>&1
if errorlevel 1 goto python_missing
py.exe -3 --version >nul 2>&1
if errorlevel 1 goto python_missing

set "CODEVIEW_COMMIT=local"
for /f "usebackq delims=" %%I in (`git rev-parse HEAD 2^>nul`) do set "CODEVIEW_COMMIT=%%I"

set "CODEVIEW_OUT=%CD%\artifacts\gui-local\windows"
set "CODEVIEW_APP_DIR=%CODEVIEW_OUT%\app"
set "CODEVIEW_APP=%CODEVIEW_APP_DIR%\codeView.exe"

for %%D in (reference-search trail readonly row-projection row-projection-contextual) do (
    if exist "%CODEVIEW_OUT%\%%D" rmdir /s /q "%CODEVIEW_OUT%\%%D"
    if errorlevel 1 goto failed
)
if not exist "%CODEVIEW_OUT%" mkdir "%CODEVIEW_OUT%"
if errorlevel 1 goto failed

echo [1/4] Building GUI probe app...
dotnet.exe restore codeView.slnx --locked-mode --disable-parallel -p:PublishAot=false -p:CodeViewPerformanceProbe=false -m:1 -nr:false
if errorlevel 1 goto failed
dotnet.exe build src\codeView\codeView.csproj -c Release --no-restore -p:PublishAot=false -p:PublishTrimmed=false -p:CodeViewPerformanceProbe=true --output "%CODEVIEW_APP_DIR%" -m:1 -nr:false
if errorlevel 1 goto failed

rem Enable disposable GUI probe mode (isolates settings under artifacts\gui-local).
set "GITHUB_ACTIONS=true"

echo [2/4] Running reference-search and UI checks (rounds=%CODEVIEW_ROUNDS%)...
set "CODEVIEW_CHROME_CAPTURE=1"
py.exe -3 tools\check_reference_search.py --app "%CODEVIEW_APP%" --output "%CODEVIEW_OUT%\reference-search" --commit "%CODEVIEW_COMMIT%" --rounds %CODEVIEW_ROUNDS%
if errorlevel 1 goto failed
set "CODEVIEW_CHROME_CAPTURE="
py.exe -3 tools\check_reference_search.py --app "%CODEVIEW_APP%" --output "%CODEVIEW_OUT%\trail" --commit "%CODEVIEW_COMMIT%" --trail --rounds 1
if errorlevel 1 goto failed

if "%CODEVIEW_MODE%"=="reference" goto success

echo [3/4] Running native read-only GUI checks (rounds=%CODEVIEW_ROUNDS%)...
set "CODEVIEW_RO_INPUTS=%CODEVIEW_OUT%\inputs-readonly"
if not exist "%CODEVIEW_RO_INPUTS%" mkdir "%CODEVIEW_RO_INPUTS%"
if errorlevel 1 goto failed
py.exe -3 -c "from pathlib import Path; p=Path(r'%CODEVIEW_RO_INPUTS%'); (p/'起動確認.cs').write_bytes('// GUI_STARTUP 日本語 😀\r\nclass StartupFixture\r\n{\r\n    // original content\r\n}\r\n'.encode('utf-8')); (p/'empty.cs').write_bytes(b''); (p/'boundary.cs').write_bytes((('日本語😀\tValue ' * 12) + '\r\n').encode('utf-8'))"
if errorlevel 1 goto failed
py.exe -3 tools\check_native_readonly.py --app "%CODEVIEW_APP%" --inputs "%CODEVIEW_RO_INPUTS%\起動確認.cs" "%CODEVIEW_RO_INPUTS%\empty.cs" "%CODEVIEW_RO_INPUTS%\boundary.cs" --output "%CODEVIEW_OUT%\readonly" --rounds %CODEVIEW_ROUNDS% --commit "%CODEVIEW_COMMIT%" --os windows
if errorlevel 1 goto failed

echo [4/4] Running row-projection GUI checks (rounds=%CODEVIEW_ROUNDS%)...
set "CODEVIEW_ROW_INPUTS=%CODEVIEW_OUT%\inputs-row"
if not exist "%CODEVIEW_ROW_INPUTS%" mkdir "%CODEVIEW_ROW_INPUTS%"
if errorlevel 1 goto failed
py.exe -3 -c "from pathlib import Path; p=Path(r'%CODEVIEW_ROW_INPUTS%'); (p/'mixed.cs').write_bytes(('before\r\n// '+'x'*(1024*1024)+' LONG_MATCH\r\n'+''.join('line'+str(i)+' 日本語😀\r\n' for i in range(100))).encode('utf-8')); (p/'empty.cs').write_bytes(b''); (p/'unicode.cs').write_bytes((('a\u0301日本語😀\tValue\r\nempty\rplain\n'*50)+'// 色分け 日本語😀\r\n').encode('utf-8')); (p/'definition.cs').write_text('class LONG_MATCH {}\n', encoding='utf-8'))"
if errorlevel 1 goto failed
py.exe -3 tools\check_row_projection.py --app "%CODEVIEW_APP%" --inputs "%CODEVIEW_ROW_INPUTS%\mixed.cs" "%CODEVIEW_ROW_INPUTS%\empty.cs" "%CODEVIEW_ROW_INPUTS%\unicode.cs" --output "%CODEVIEW_OUT%\row-projection" --rounds %CODEVIEW_ROUNDS% --commit "%CODEVIEW_COMMIT%" --os windows
if errorlevel 1 goto failed

if not "%CODEVIEW_MODE%"=="full" goto success
py.exe -3 tools\check_row_projection.py --app "%CODEVIEW_APP%" --inputs "%CODEVIEW_ROW_INPUTS%\mixed.cs" "%CODEVIEW_ROW_INPUTS%\empty.cs" "%CODEVIEW_ROW_INPUTS%\unicode.cs" --output "%CODEVIEW_OUT%\row-projection-contextual" --rounds %CODEVIEW_ROUNDS% --commit "%CODEVIEW_COMMIT%" --os windows --contextual
if errorlevel 1 goto failed

:success
echo GUI validation passed (%CODEVIEW_MODE%): "%CODEVIEW_OUT%"
popd
endlocal & exit /b 0
:failed
set "CODEVIEW_EXIT=%ERRORLEVEL%"
if "%CODEVIEW_EXIT%"=="0" set "CODEVIEW_EXIT=1"
echo ERROR: GUI validation failed. Check the output above. 1>&2
goto finish
:sdk_missing
echo ERROR: Install the .NET SDK specified in global.json. 1>&2
goto finish
:python_missing
echo ERROR: Install Python 3 with the py launcher for GUI validation scripts. 1>&2
:finish
popd
endlocal & exit /b %CODEVIEW_EXIT%
:usage
echo Usage: test-gui-windows.bat [--full ^| --reference-only] 1>&2
endlocal & exit /b 2
