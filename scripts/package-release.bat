@echo off
rem Zips every folder publish\<rid> (win-x64, osx-arm64, linux-x64) as publish\PawnForgeCS-<version>-<rid>.zip
rem and writes publish\SHA256SUMS.txt. Run from the repository root AFTER the dotnet publish step:
rem   scripts\package-release.bat 1.0
setlocal enabledelayedexpansion
set V=%1
if "%V%"=="" set V=1.0
del publish\SHA256SUMS.txt 2>nul
for %%R in (win-x64 osx-arm64 linux-x64) do (
  if exist publish\%%R (
    rmdir /s /q publish\PawnForgeCS-%V%-%%R 2>nul
    xcopy /e /i /q publish\%%R publish\PawnForgeCS-%V%-%%R >nul
    copy README.md publish\PawnForgeCS-%V%-%%R >nul
    copy LICENSE publish\PawnForgeCS-%V%-%%R >nul
    copy THIRD-PARTY-NOTICES.md publish\PawnForgeCS-%V%-%%R >nul
    copy PawnforgeCS-feature-list.md publish\PawnForgeCS-%V%-%%R >nul
    del publish\PawnForgeCS-%V%-%%R.zip 2>nul
    tar -a -c -f publish\PawnForgeCS-%V%-%%R.zip -C publish PawnForgeCS-%V%-%%R
    rmdir /s /q publish\PawnForgeCS-%V%-%%R
    set N=0
    for /f "skip=1 tokens=*" %%H in ('certutil -hashfile publish\PawnForgeCS-%V%-%%R.zip SHA256') do if !N!==0 (set N=1& echo %%H  PawnForgeCS-%V%-%%R.zip>>publish\SHA256SUMS.txt)
  )
)
type publish\SHA256SUMS.txt

