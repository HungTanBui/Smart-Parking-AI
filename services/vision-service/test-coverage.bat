@echo off
title Smart Parking AI - Vision Test and Code Coverage
echo =====================================================================
echo    SMART PARKING AI - VISION SERVICE UNIT TEST + COVERAGE (TARGET: 90%%)
echo =====================================================================
echo.

cd /d "%~dp0"

rem Python: tham so 1, hoac .venv cua service, hoac venv chung D:\smart-parking\venv, cuoi cung la python tren PATH
set PY=%~1
if "%PY%"=="" if exist ".venv\Scripts\python.exe" set PY=.venv\Scripts\python.exe
if "%PY%"=="" if exist "D:\smart-parking\venv\Scripts\python.exe" set PY=D:\smart-parking\venv\Scripts\python.exe
if "%PY%"=="" set PY=python

echo [1/3] Kiem tra pytest va pytest-cov (%PY%)...
"%PY%" -c "import pytest, pytest_cov" 2>nul
if %ERRORLEVEL% NEQ 0 (
    echo [THONG BAO] Dang cai pytest-cov...
    "%PY%" -m pip install pytest==8.4.2 pytest-cov==7.0.0
)

echo.
echo [2/3] Don dep ket qua cu...
rmdir /s /q CoverageReport 2>nul
rmdir /s /q test-results 2>nul
del /q coverage.xml 2>nul
del /q .coverage 2>nul

echo.
echo [3/3] Chay pytest va do coverage (app, dataset, eval)...
"%PY%" -m pytest --cov --cov-report=term-missing --cov-report=xml --cov-report=html --junitxml=test-results/junit-vision.xml
set RESULT=%ERRORLEVEL%

echo.
echo =====================================================================
if %RESULT% NEQ 0 (
    echo [LOI] Co test that bai hoac coverage duoi 90%% ^(xem bang o tren^).
) else (
    echo [HOAN TAT] Tat ca test pass va coverage dat nguong.
)
echo   Bao cao HTML : %~dp0CoverageReport\index.html
echo   Cho Sonar    : %~dp0coverage.xml
echo =====================================================================
exit /b %RESULT%
