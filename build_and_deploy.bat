@echo off
echo Building NFB Accessibility Mod...
dotnet build NFBAccessibility.csproj -c Release

if %errorlevel% neq 0 (
    echo BUILD FAILED. Check the errors above.
    pause
    exit /b 1
)

echo.
echo Copying mod to BepInEx plugins folder...
copy /Y "bin\Release\net46\NFBAccessibility.dll" "C:\Program Files (x86)\Steam\steamapps\common\Not For Broadcast\BepInEx\plugins\"

if %errorlevel% neq 0 (
    echo COPY FAILED. You may need to run this as Administrator.
    pause
    exit /b 1
)

echo.
echo Done! Mod deployed successfully.
echo Launch the game and listen for the speech announcement.
pause
