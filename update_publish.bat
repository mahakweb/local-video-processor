@echo off
taskkill /IM ZanburakVideoProcessor.exe /F >nul 2>&1
robocopy "C:\zanburak\local-video-processor\publish_latest" "C:\zanburak\local-video-processor\publish" /MIR /R:1 /W:1 >nul 2>&1
echo Updated successfully!
