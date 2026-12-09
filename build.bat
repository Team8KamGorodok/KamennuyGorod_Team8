@echo off
chcp 65001 >nul
setlocal

rem Сборка пакета для заказчика: dist\Prototype.zip
rem Заказчик распаковывает архив и запускает KamGorodPrototype.exe. Ничего ставить не нужно.
rem Нужно на ПК разработчика: .NET SDK, Python 3.10–3.12, интернет (при первом запуске).
rem Окружение Python и модели подготавливает setup.bat — build.bat вызывает его сам.
rem Автономный пакет включает GigaAM-v4, VAD, FFmpeg и Qwen.

set "ROOT=%~dp0"
set "PY=%ROOT%transcriber\.venv-gigaam\Scripts\python.exe"
set "DIST=%ROOT%dist"
set "PKG=%DIST%\Prototype"
set "WORK=%ROOT%build"

rem Окружение Python, зависимости и модели: создаются или докачиваются, если их нет.
call "%ROOT%setup.bat" %* || goto fail

echo.
echo === 1/6 Очистка dist и build ===
if exist "%DIST%" rmdir /s /q "%DIST%"
if exist "%WORK%" rmdir /s /q "%WORK%"
mkdir "%PKG%" || goto fail

echo.
echo === 2/6 Публикация программы (.NET внутри exe) ===
dotnet publish "%ROOT%KamGorodPrototype\KamGorodPrototype\KamGorodPrototype.csproj" ^
    -c Release -r win-x64 --self-contained true ^
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none ^
    -o "%PKG%" || goto fail

echo.
echo === 3/6 Сборка transcribe.exe (Python внутри) ===
"%PY%" -m pip install --quiet pyinstaller==6.22.3 || goto fail
"%PY%" -m PyInstaller --noconfirm --clean --onedir --console --name transcribe ^
    --distpath "%PKG%\transcriber" --workpath "%WORK%\pyinstaller" --specpath "%WORK%" ^
    --collect-all sherpa_onnx --collect-all sherpa_onnx_core --collect-all gigaam --collect-all hydra --collect-all torchaudio --collect-all onnxruntime ^
    "%ROOT%transcriber\transcribe.py" || goto fail
"%PY%" -m PyInstaller --noconfirm --clean --onefile --console --name export_excel ^
    --distpath "%PKG%\transcriber" --workpath "%WORK%\pyinstaller" --specpath "%WORK%" ^
    --add-data "%ROOT%transcriber\kam.xlsx;." "%ROOT%transcriber\export_excel.py" || goto fail

echo.
echo === 4/6 Подсказка, ключевые слова и модели ===
if not exist "%ROOT%analysis\runtime\llama-server.exe" goto fail
mkdir "%PKG%\analysis\models" || goto fail
copy /y "%ROOT%analysis\checklist.txt" "%PKG%\analysis\" >nul || goto fail
copy /y "%ROOT%analysis\models\qwen2.5-3b-instruct-q4_k_m.gguf" "%PKG%\analysis\models\" >nul || goto fail
for %%I in (00001 00002 00003) do (
    copy /y "%ROOT%analysis\models\qwen2.5-14b-instruct-q4_k_m-%%I-of-00003.gguf" "%PKG%\analysis\models\" >nul || goto fail
)
robocopy "%ROOT%analysis\runtime" "%PKG%\analysis\runtime" /E /NFL /NDL /NJH /NJS /NP >nul
if errorlevel 8 goto fail
robocopy "%ROOT%models\GigaAM-v4-RNNT" "%PKG%\models\GigaAM-v4-RNNT" /E /NFL /NDL /NJH /NJS /NP >nul
if errorlevel 8 goto fail

echo.
echo === 5/6 Проверка transcribe.exe (загрузка каждой модели) ===
"%PKG%\analysis\runtime\llama-server.exe" --version || goto fail
"%PY%" -c "import wave,sys; f=wave.open(sys.argv[1],'wb'); f.setparams((1,2,16000,0,'NONE','')); f.writeframes(bytes(32000)); f.close()" "%WORK%\smoke.wav" || goto fail
for /d %%M in ("%PKG%\models\*") do (
    echo   модель %%~nxM
    "%PKG%\transcriber\transcribe\transcribe.exe" --model "%%M" --output-dir "%WORK%\smoke\%%~nxM" "%WORK%\smoke.wav"
    if not exist "%WORK%\smoke\%%~nxM\smoke-*.json" goto fail
    if errorlevel 1 (
        echo [ОШИБКА] transcribe.exe не смог загрузить модель %%~nxM — смотрите вывод выше.
        goto fail
    )
)
if exist "%PKG%\output" rmdir /s /q "%PKG%\output"

echo.
echo === 6/6 Упаковка в zip ===
rem tar из Windows 10+: в отличие от Compress-Archive, нормально пакует файлы больше 2 ГБ и работает быстрее.
pushd "%DIST%" || goto fail
tar -a -c -f Prototype.zip Prototype
if errorlevel 1 (
    popd
    goto fail
)
popd

echo.
echo Готово: %DIST%\Prototype.zip
endlocal
exit /b 0

:fail
echo.
echo Сборка прервана.
endlocal
exit /b 1
