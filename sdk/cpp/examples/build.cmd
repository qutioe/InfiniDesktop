@echo off
rem Builds the C++ example plugins (Clock, Counter, Plasma) next to their plugin.json files.
rem Uses MinGW g++ if it's on PATH, otherwise MSVC cl (run it from a "Developer Command Prompt").
setlocal
cd /d "%~dp0"
where g++ >nul 2>nul
if %errorlevel%==0 goto gcc
where cl >nul 2>nul
if %errorlevel%==0 goto msvc
echo Neither g++ (MinGW) nor cl (Visual Studio) is on PATH.
exit /b 1

:gcc
for %%p in (Clock Counter Plasma) do (
  echo g++ %%p
  g++ -std=c++17 -O2 -Wall -static -o %%p\%%p.exe %%p\%%p.cpp || exit /b 1
)
exit /b 0

:msvc
for %%p in (Clock Counter Plasma) do (
  echo cl %%p
  cl /nologo /std:c++17 /EHsc /O2 /W4 /utf-8 /Fo%%p\ /Fe%%p\%%p.exe %%p\%%p.cpp || exit /b 1
  del %%p\%%p.obj 2>nul
)
exit /b 0
