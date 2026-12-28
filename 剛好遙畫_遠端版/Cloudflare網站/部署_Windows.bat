@echo off
chcp 65001 >nul
cd /d "%~dp0"
where node >nul 2>nul
if errorlevel 1 goto nonode
node deploy.mjs
pause
exit /b
:nonode
echo Node.js is required. 請先安裝 Node.js LTS，再執行一次。
start "" https://nodejs.org/
pause
