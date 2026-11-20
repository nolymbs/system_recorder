@echo off
setlocal
echo ===================================================
echo     Uninstall System Recorder
echo ===================================================
echo.

echo Terminating running instances...
taskkill /f /im SystemRecorder.exe >nul 2>&1
taskkill /f /im MouseAndKeyCounter.exe >nul 2>&1

echo Removing startup registry entry...
reg delete "HKCU\Software\Microsoft\Windows\CurrentVersion\Run" /v "SystemRecorder" /f >nul 2>&1
reg delete "HKCU\Software\Microsoft\Windows\CurrentVersion\Run" /v "MouseAndKeyCounter" /f >nul 2>&1

echo Removing Windows Installed Programs registry key...
reg delete "HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\SystemRecorder" /f >nul 2>&1
reg delete "HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\MouseAndKeyCounter" /f >nul 2>&1

echo Removing Desktop shortcuts...
del /f /q "%USERPROFILE%\Desktop\System Recorder.lnk" >nul 2>&1
del /f /q "%USERPROFILE%\Desktop\Mouse and Key Press Counter.lnk" >nul 2>&1

echo Removing Start Menu shortcuts...
del /f /q "%APPDATA%\Microsoft\Windows\Start Menu\Programs\System Recorder.lnk" >nul 2>&1
del /f /q "%APPDATA%\Microsoft\Windows\Start Menu\Programs\Mouse and Key Press Counter.lnk" >nul 2>&1

echo Removing installed application files...
rd /s /q "%LOCALAPPDATA%\Programs\SystemRecorder" >nul 2>&1
rd /s /q "%LOCALAPPDATA%\Programs\MouseAndKeyCounter" >nul 2>&1

echo.
echo System Recorder has been completely uninstalled.
echo.
pause
