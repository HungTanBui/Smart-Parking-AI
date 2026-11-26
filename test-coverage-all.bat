@echo off
title Smart Parking AI - All Tests and Code Coverage
echo =====================================================================
echo    SMART PARKING AI - TAT CA UNIT TEST + COVERAGE (VISION, NAVI, TOOLING)
echo =====================================================================
echo.
rem Cach dung: test-coverage-all.bat [duong-dan-python]
rem Python: tham so 1, hoac D:\smart-parking\venv, cuoi cung la python tren PATH.
rem Moi phan van chay du phan truoc fail; ket qua tong hop o cuoi.

cd /d "%~dp0"

set PY=%~1
if "%PY%"=="" if exist "D:\smart-parking\venv\Scripts\python.exe" set PY=D:\smart-parking\venv\Scripts\python.exe
if "%PY%"=="" set PY=python
set NO_PAUSE=1
set FAILED=

echo [1/5] Vision service (pytest, nguong 90%%)...
call "%~dp0services\vision-service\test-coverage.bat" "%PY%"
if errorlevel 1 set FAILED=%FAILED% vision

echo.
echo [2/5] Navi assistant-service (.NET unit + integration, ReportGenerator)...
call "%~dp0services\assistant-service\test-coverage.bat"
if errorlevel 1 set FAILED=%FAILED% assistant

for %%D in (llm stt tools) do (
    echo.
    echo [Python] assistant-service\%%D ^(pytest --cov^)...
    pushd "%~dp0services\assistant-service\%%D"
    "%PY%" -m pytest -q --cov=. --cov-report=term --cov-report=xml:coverage.xml --cov-report=html:CoverageReport -p no:cacheprovider
    if errorlevel 1 call set FAILED=%%FAILED%% %%D
    popd
)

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
