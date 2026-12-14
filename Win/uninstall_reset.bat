@echo off
setlocal
title KanoAyu Partition Magic for Windows - 設定リセット / アンインストール
echo ========================================================================
echo   KanoAyu Partition Magic for Windows  設定リセット・アンインストール
echo ========================================================================
echo.
echo [1] 設定ファイル・ログ・レジストリのみリセット (アプリ本体は残す)
echo [2] 完全アンインストール (設定・レジストリ・Program Files・ショートカット削除)
echo [0] キャンセル
echo.
set /p CHOICE=番号を入力してください (0/1/2): 
if "%CHOICE%"=="0" goto :END
if "%CHOICE%"=="1" goto :RESET_ONLY
if "%CHOICE%"=="2" goto :FULL_UNINSTALL
echo 無効な入力です。終了します。
goto :END

:RESET_ONLY
echo.
echo 設定ファイル・ログ・HKCUレジストリをリセットしています...
if exist "%APPDATA%\KanoAyuPartitionMagic" rmdir /s /q "%APPDATA%\KanoAyuPartitionMagic"
if exist "%LOCALAPPDATA%\KanoAyuPartitionMagic" rmdir /s /q "%LOCALAPPDATA%\KanoAyuPartitionMagic"
reg delete "HKCU\Software\KanoAyu\PartitionMagic" /f >nul 2>&1
echo 設定リセットが完了しました！
echo ※ ドキュメントフォルダのバックアップ (.kapm-ptbackup) は安全のため保持しています。
goto :END

:FULL_UNINSTALL
echo.
echo 実行中のアプリを終了しています...
taskkill /f /im KanoAyuPartitionMagic.exe >nul 2>&1
echo 設定ファイル・ログ・HKCUレジストリを削除しています...
if exist "%APPDATA%\KanoAyuPartitionMagic" rmdir /s /q "%APPDATA%\KanoAyuPartitionMagic"
if exist "%LOCALAPPDATA%\KanoAyuPartitionMagic" rmdir /s /q "%LOCALAPPDATA%\KanoAyuPartitionMagic"
reg delete "HKCU\Software\KanoAyu\PartitionMagic" /f >nul 2>&1
if exist "C:\Program Files\KanoAyu Partition Magic\unins000.exe" (
    echo Inno Setup アンインストーラーを起動しています...
    "C:\Program Files\KanoAyu Partition Magic\unins000.exe" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART
)
if exist "C:\Program Files\KanoAyu Partition Magic" (
    rmdir /s /q "C:\Program Files\KanoAyu Partition Magic"
)
if exist "%APPDATA%\Microsoft\Windows\Start Menu\Programs\かのあゆTools\KanoAyu Partition Magic.lnk" (
    del /f /q "%APPDATA%\Microsoft\Windows\Start Menu\Programs\かのあゆTools\KanoAyu Partition Magic.lnk"
)
echo 完全アンインストールが完了しました！
goto :END

:END
echo.
pause
endlocal
