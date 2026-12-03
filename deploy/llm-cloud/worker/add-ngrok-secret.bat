@echo off
rem Them NGROK_AUTHTOKEN vao Worker (notebook bat tu dong se xin khoa nay tu Worker).
cd /d "%~dp0"
echo Copy authtoken tu dashboard ngrok (muc "Your Authtoken"), dan vao day roi Enter. Khoa se khong hien ra.
call npx wrangler secret put NGROK_AUTHTOKEN
pause
