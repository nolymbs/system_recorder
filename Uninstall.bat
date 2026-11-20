@echo off
setlocal
echo ===================================================
echo     Uninstall Mouse and Key Press Counter
echo ===================================================
echo.

echo Terminating running instances...
taskkill /f /im MouseAndKeyCounter.exe >nul 2>&1

echo Removing startup registry entry...
reg delete "HKCU\Software\Microsoft\Windows\CurrentVersion\Run" /v "MouseAndKeyCounter" /f >nul 2>&1

echo Removing Desktop shortcut...
del /f /q "%USERPROFILE%\Desktop\Mouse and Key Press Counter.lnk" >nul 2>&1

echo Removing Start Menu shortcut...
del /f /q "%APPDATA%\Microsoft\Windows\Start Menu\Programs\Mouse and Key Press Counter.lnk" >nul 2>&1

echo Removing installed application files...
rd /s /q "%LOCALAPPDATA%\Programs\MouseAndKeyCounter" >nul 2>&1

echo.
echo Mouse and Key Press Counter has been uninstalled successfully.
echo.
pause

