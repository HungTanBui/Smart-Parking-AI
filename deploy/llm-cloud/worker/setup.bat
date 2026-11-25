@echo off
rem Cai Cloudflare Worker "smartparking-llm-gateway" (cong vao model tro ly, tu bat notebook Kaggle khi can).
rem Chay 1 lan tren may nguoi quan ly. Ban tu dang nhap va tu dan khoa - khoa khong hien ra man hinh.
rem Can: tai khoan Cloudflare (mien phi), Node.js 18+. Xem deploy\llm-cloud\README.md.
cd /d "%~dp0"
if not exist node_modules\wrangler call npm install --no-fund --no-audit

echo.
echo === Buoc 1/5: dang nhap Cloudflare (trinh duyet se mo, bam Allow) ===
call npx wrangler login
if errorlevel 1 goto fail

echo.
echo === Buoc 2/5: deploy Worker (lan dau se hoi ten subdomain workers.dev) ===
call npx wrangler deploy
if errorlevel 1 goto fail

echo.
echo === Buoc 3/5: LLM_API_KEY - khoa chung giua assistant, Worker va notebook ===
echo Tao mot chuoi ngau nhien dai (vi du: PowerShell [guid]::NewGuid().ToString('N')*2), dan vao day roi Enter.
call npx wrangler secret put LLM_API_KEY
if errorlevel 1 goto fail

echo.
echo === Buoc 4/5: KAGGLE_API_TOKEN - de Worker bat notebook ===
echo Kaggle - Settings - API - Create New Token, dan token vao day roi Enter.
call npx wrangler secret put KAGGLE_API_TOKEN
if errorlevel 1 goto fail

echo.
echo === Buoc 5/5: NGROK_AUTHTOKEN - notebook xin khoa nay tu Worker khi duoc bat tu dong ===
echo Dashboard ngrok - Your Authtoken, dan vao day roi Enter.
call npx wrangler secret put NGROK_AUTHTOKEN
if errorlevel 1 goto fail

echo.
echo XONG. URL Worker in o Buoc 2. Nho dat LLM_API_KEY va NGROK_AUTHTOKEN vao Kaggle Secrets (chay tay tren web).
pause
exit /b 0

:fail
echo.
echo Co loi o buoc tren.
pause
exit /b 1
