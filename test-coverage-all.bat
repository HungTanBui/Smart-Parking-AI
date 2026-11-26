@echo off
setlocal
title Smart Parking AI - All Tests and Code Coverage
echo =====================================================================
echo    SMART PARKING AI - TAT CA UNIT TEST + COVERAGE (VISION, NAVI, TOOLING)
echo =====================================================================
echo.
rem Cach dung: test-coverage-all.bat [duong-dan-python]
rem Python cho moi phan: tham so 1, hoac .venv cua thu muc do, hoac D:\smart-parking\venv, cuoi cung la python tren PATH.
rem Moi phan van chay du phan truoc fail; ket qua tong hop o cuoi.

cd /d "%~dp0"

set "ARG_PY=%~1"
if not "%ARG_PY%"=="" for %%I in ("%ARG_PY%") do set "ARG_PY=%%~fI"
set NO_PAUSE=1
set FAILED=

echo [1/3] Vision service (pytest, nguong 90%%)...
call "%~dp0services\vision-service\test-coverage.bat" "%ARG_PY%"
if errorlevel 1 set FAILED=%FAILED% vision

echo.
echo [2/3] Navi assistant-service (.NET unit + integration, ReportGenerator)...
call "%~dp0services\assistant-service\test-coverage.bat"
if errorlevel 1 set FAILED=%FAILED% assistant

echo.
echo [3/3] Navi tooling: llm, stt, tools (pytest, nguong trong .coveragerc)...
for %%D in (llm stt tools) do call :pytest_dir %%D

echo.
echo =====================================================================
if defined FAILED (
    echo [LOI] Phan co test that bai hoac coverage duoi nguong:%FAILED%
) else (
    echo [HOAN TAT] Tat ca test AI pass va coverage dat nguong.
)
echo   Vision    : %~dp0services\vision-service\CoverageReport\index.html
echo   Assistant : %~dp0services\assistant-service\CoverageReport\index.html
echo   llm/stt/tools : services\assistant-service\^<thu muc^>\CoverageReport\index.html
echo =====================================================================
if defined FAILED exit /b 1
exit /b 0

rem Chay pytest --cov trong services\assistant-service\<thu muc>; nguon va nguong lay tu .coveragerc cua thu muc do.
:pytest_dir
echo.
echo [Python] assistant-service\%1 ...
pushd "%~dp0services\assistant-service\%1"
set "TOOL_PY=%ARG_PY%"
if "%TOOL_PY%"=="" if exist ".venv\Scripts\python.exe" set "TOOL_PY=%CD%\.venv\Scripts\python.exe"
if "%TOOL_PY%"=="" if exist "D:\smart-parking\venv\Scripts\python.exe" set "TOOL_PY=D:\smart-parking\venv\Scripts\python.exe"
if "%TOOL_PY%"=="" set "TOOL_PY=python"
"%TOOL_PY%" -c "import pytest, pytest_cov" 2>nul
if errorlevel 1 (
    echo [LOI] %TOOL_PY% chua co pytest va pytest-cov. Cai bang: "%TOOL_PY%" -m pip install pytest pytest-cov
    set FAILED=%FAILED% %1
    popd
    exit /b 0
)
"%TOOL_PY%" -m pytest -q --cov --cov-report=term --cov-report=xml:coverage.xml --cov-report=html:CoverageReport -p no:cacheprovider
if errorlevel 1 set FAILED=%FAILED% %1
popd
exit /b 0
