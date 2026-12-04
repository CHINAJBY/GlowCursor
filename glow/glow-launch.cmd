@echo off
rem Launcher wrapper for Task Scheduler.
rem
rem schtasks /TR chokes on a command line that mixes wscript.exe with //B //Nologo
rem and a quoted script path -- it reports "The system cannot find the path
rem specified" instead of saying the command line was unparseable. Routing
rem through a .cmd file gives the task a single, quote-free executable to run.
cd /d "%~dp0"
start "" /b wscript.exe //B //Nologo "%~dp0start-glow.vbs"
