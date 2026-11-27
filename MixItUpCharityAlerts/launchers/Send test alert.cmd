@echo off
rem Full path: cmd skips the current folder when NoDefaultCurrentDirectoryInExePath is set.
set "AMOUNT="
set /p "AMOUNT=Test donation amount in kr. (press Enter for 50): "
"%~dp0CharityAlerts.exe" --test "%AMOUNT%"
