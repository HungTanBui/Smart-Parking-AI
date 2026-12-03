@echo off
title Smart Parking AI - Vision SonarQube Scanner
echo =====================================================================
echo    SMART PARKING AI - VISION SERVICE SONARQUBE QUALITY SCAN
echo =====================================================================
echo.
rem Cach dung: sonar-scan.bat [token] [duong-dan-python]
rem SonarQube mac dinh o http://localhost:9000 (doi bang bien moi truong SONAR_HOST truoc khi chay).
rem Chua co server: docker compose -f ..\..\docker-compose.sonarqube.yml up -d

cd /d "%~dp0"

if "%SONAR_HOST%"=="" set SONAR_HOST=http://localhost:9000
set PROJECT_KEY=SmartParkingAI-Vision

set USER_TOKEN=%~1
if "%USER_TOKEN%"=="" (
    echo [THONG BAO] Nhap Analysis Token duoc tao tu %SONAR_HOST% ^(My Account -^> Security^)
    set /p USER_TOKEN="Nhap SonarQube Analysis Token: "
)
if not "%USER_TOKEN%"=="" set USER_TOKEN=%USER_TOKEN:"=%
if "%USER_TOKEN%"=="" (
    echo [LOI] Token khong duoc de trong!
    pause
    exit /b 1
)
rem Token chi di qua bien moi truong, khong nam tren dong lenh
set SONAR_TOKEN=%USER_TOKEN%

echo.
echo [1/2] Chay unit test va tao coverage.xml...
call "%~dp0test-coverage.bat" %2
if not exist coverage.xml (
    echo [LOI] Khong tao duoc coverage.xml, dung lai.
    pause
    exit /b 1
)
if %ERRORLEVEL% NEQ 0 echo [CANH BAO] Co test that bai hoac coverage duoi nguong, van gui ket qua len Sonar de xem chi tiet.

echo.
echo [2/2] Gui ket qua len SonarQube...
where sonar-scanner >nul 2>nul
if %ERRORLEVEL% EQU 0 (
    call sonar-scanner -Dsonar.host.url=%SONAR_HOST%
) else (
    echo [THONG BAO] Khong thay sonar-scanner tren PATH, dung Docker image sonarsource/sonar-scanner-cli...
    set DOCKER_SONAR_HOST=%SONAR_HOST:localhost=host.docker.internal%
    call docker run --rm -e SONAR_HOST_URL=%%DOCKER_SONAR_HOST%% -e SONAR_TOKEN -v "%~dp0.:/usr/src" sonarsource/sonar-scanner-cli
)
if %ERRORLEVEL% NEQ 0 (
    echo [LOI] Gui len SonarQube that bai. Kiem tra server %SONAR_HOST% va token.
    pause
    exit /b %ERRORLEVEL%
)

echo.
echo =====================================================================
echo [HOAN TAT] Xem ket qua tai: %SONAR_HOST%/dashboard?id=%PROJECT_KEY%
echo =====================================================================
start "" "%SONAR_HOST%/dashboard?id=%PROJECT_KEY%"
pause
