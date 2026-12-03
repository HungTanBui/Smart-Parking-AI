@echo off
title Smart Parking AI - SonarQube Scanner
echo =====================================================================
echo    SMART PARKING AI ASSISTANT - SONARQUBE QUALITY SCAN
echo =====================================================================
echo.

cd /d "%~dp0"

set SONAR_HOST=http://localhost:9000
set PROJECT_KEY=SmartParkingAI-Assistant
set PROJECT_NAME=SmartParkingAI-Assistant

set CLI_TOKEN=%~1
if not "%CLI_TOKEN%"=="" (
    set USER_TOKEN=%CLI_TOKEN%
) else (
    echo [THONG BAO] Nhap Analysis Token duoc tao tu http://localhost:9000 (My Account -^> Security)
    set /p USER_TOKEN="Nhap SonarQube Analysis Token: "
)

if not "%USER_TOKEN%"=="" (
    set USER_TOKEN=%USER_TOKEN:"=%
)

if "%USER_TOKEN%"=="" (
    echo [LOI] Token khong duoc de trong!
    echo Vui long truy cap http://localhost:9000 de tao Token va chay lai.
    pause
    exit /b 1
)

set SONAR_TOKEN=%USER_TOKEN%

echo.
echo [1/4] Kiem tra cong cu dotnet-sonarscanner...
set SCANNER_EXE=dotnet-sonarscanner
where dotnet-sonarscanner >nul 2>nul
if %ERRORLEVEL% NEQ 0 (
    if exist "%USERPROFILE%\.dotnet\tools\dotnet-sonarscanner.exe" (
        set SCANNER_EXE="%USERPROFILE%\.dotnet\tools\dotnet-sonarscanner.exe"
    ) else (
        echo [THONG BAO] Dang cai dat dotnet-sonarscanner global...
        dotnet tool install --global dotnet-sonarscanner
        set SCANNER_EXE="%USERPROFILE%\.dotnet\tools\dotnet-sonarscanner.exe"
    )
)

echo.
echo [2/4] Khoi dong phien phan tich SonarQube...
%SCANNER_EXE% begin ^
  /k:"%PROJECT_KEY%" ^
  /n:"%PROJECT_NAME%" ^
  /d:sonar.host.url="%SONAR_HOST%" ^
  /d:sonar.token="%SONAR_TOKEN%" ^
  /d:sonar.inclusions="src/**" ^
  /d:sonar.exclusions="tests/**,**/*Tests*/**,llm/**,stt/**,tts/**,tools/**,**/wwwroot/**" ^
  /d:sonar.test.exclusions="**/*" ^
  /d:sonar.cs.opencover.reportsPaths="%~dp0TestResults/**/coverage.opencover.xml" ^
  /d:sonar.coverage.exclusions="**/Program.cs,**/DependencyInjection.cs,**/Infrastructure/Llm/**,**/Infrastructure/Speech/**,**/Infrastructure/Directions/SerpApi*,**/*.g.cs,**/tests/**" ^
  /d:sonar.cpd.exclusions="**/*.g.cs,**/tests/**"

if %ERRORLEVEL% NEQ 0 (
    echo [LOI] Khong the ket noi den SonarQube hoac token khong hop le!
    echo Vui long kiem tra container SonarQube tai http://localhost:9000
    pause
    exit /b %ERRORLEVEL%
)

echo.
echo [3/4] Build Solution va chay Unit Tests thu thap Coverage...
rmdir /s /q TestResults 2>nul
dotnet build SmartParking.Assistant.slnx --no-incremental

dotnet test tests/SmartParking.Assistant.UnitTests --no-build --collect:"XPlat Code Coverage" --results-directory ./TestResults/Assistant -- DataCollectionRunSettings.DataCollectors.DataCollector.Configuration.Format=opencover
dotnet test tests/SmartParking.Assistant.IntegrationTests --no-build --collect:"XPlat Code Coverage" --results-directory ./TestResults/AssistantApi -- DataCollectionRunSettings.DataCollectors.DataCollector.Configuration.Format=opencover

echo.
echo [4/4] Ket thuc phien phan tich va gui ket qua len SonarQube...
%SCANNER_EXE% end /d:sonar.token="%SONAR_TOKEN%"

echo.
echo =====================================================================
echo [HOAN TAT] Kiem tra ket qua phan tich va Quality Gate tai:
echo           %SONAR_HOST%/dashboard?id=%PROJECT_KEY%
echo =====================================================================
echo.
echo [DEMO] Dang tu dong mo SonarQube Dashboard tren trinh duyet...
start "" "%SONAR_HOST%/dashboard?id=%PROJECT_KEY%"
pause
