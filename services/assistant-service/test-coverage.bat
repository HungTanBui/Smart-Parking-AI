@echo off
setlocal
title Smart Parking AI - Test and Code Coverage Runner
echo =====================================================================
echo    SMART PARKING AI ASSISTANT - UNIT TEST AND CODE COVERAGE
echo =====================================================================
echo.

cd /d "%~dp0"

echo [1/3] Don dep ket qua test va bao cao cu...
rmdir /s /q TestResults 2>nul
rmdir /s /q CoverageReport 2>nul

echo.
echo [2/3] Dang chay Unit Tests va thu thap Code Coverage (Coverlet)...
dotnet test tests/SmartParking.Assistant.UnitTests --settings coverlet.runsettings --collect:"XPlat Code Coverage" --results-directory ./TestResults/Assistant
if %ERRORLEVEL% NEQ 0 (
    echo [LOI] Co test case trong SmartParking.Assistant.UnitTests that bai!
    echo Neu assistant-service dang chay va khoa DLL thi tat no truoc.
    if not defined NO_PAUSE pause
    exit /b %ERRORLEVEL%
)

rem Integration tests host the real API in memory (WebApplicationFactory): no database or LLM needed.
dotnet test tests/SmartParking.Assistant.IntegrationTests --settings coverlet.runsettings --collect:"XPlat Code Coverage" --results-directory ./TestResults/AssistantApi
if %ERRORLEVEL% NEQ 0 (
    echo [LOI] Co test case trong SmartParking.Assistant.IntegrationTests that bai!
    if not defined NO_PAUSE pause
    exit /b %ERRORLEVEL%
)

echo.
echo [3/3] Dang tao bao cao HTML truc quan (ReportGenerator)...
set REPORTGEN_EXE=reportgenerator
where reportgenerator >nul 2>nul
if %ERRORLEVEL% NEQ 0 (
    if exist "%USERPROFILE%\.dotnet\tools\reportgenerator.exe" (
        set REPORTGEN_EXE="%USERPROFILE%\.dotnet\tools\reportgenerator.exe"
    ) else (
        echo [THONG BAO] Chua cai dat tool 'reportgenerator'. Dang tien hanh cai dat global...
        dotnet tool install --global dotnet-reportgenerator-globaltool
        set REPORTGEN_EXE="%USERPROFILE%\.dotnet\tools\reportgenerator.exe"
    )
)

rem Every layer is counted (LLM, TTS and SerpApi adapters are tested with fake HTTP); only source-generated code is left out.
%REPORTGEN_EXE% -reports:"./TestResults/**/coverage.cobertura.xml" -targetdir:"./CoverageReport" -reporttypes:"Html;TextSummary" -assemblyfilters:"-Microsoft.*" -classfilters:"-*Generated*" -filefilters:"-*.g.cs;-*.generated.cs"
if %ERRORLEVEL% NEQ 0 (
    echo [LOI] Khong tao duoc bao cao coverage ^(ReportGenerator^). Cai bang: dotnet tool install --global dotnet-reportgenerator-globaltool
    if not defined NO_PAUSE pause
    exit /b 1
)

echo.
echo =====================================================================
echo               KET QUA TONG QUAN CODE COVERAGE
echo =====================================================================
if exist ".\CoverageReport\Summary.txt" (
    type .\CoverageReport\Summary.txt
)
echo =====================================================================
echo [HOAN TAT] Chi tiet bao cao HTML duoc luu tai:
echo           %~dp0CoverageReport\index.html
echo =====================================================================
echo.
echo [DEMO] Dang tu dong mo bao cao tren trinh duyet...
if not defined NO_PAUSE start "" "%~dp0CoverageReport\index.html"
if not defined NO_PAUSE pause
exit /b 0
