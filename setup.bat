@echo off
chcp 65001 >nul
setlocal

rem Подготовка проекта после клонирования: окружение Python, зависимости, модели Whisper.
rem Запуск: setup.bat            — модели small и medium
rem         setup.bat small      — только small (быстрее, ~0.5 ГБ)
rem Повторный запуск безопасен: то, что уже есть, пропускается.
rem Нужно: 64-битный Python 3.10–3.12 и интернет. Python 3.13+ не подходит: под него нет нужных пакетов (onnxruntime).

set "ROOT=%~dp0"
set "VENV=%ROOT%transcriber\.venv"
set "PY=%VENV%\Scripts\python.exe"
set "MODELS=%*"
set "PYCHECK=import sys, struct; sys.exit(0 if (3, 10) <= sys.version_info[:2] <= (3, 12) and struct.calcsize('P') == 8 else 1)"
if "%MODELS%"=="" set "MODELS=small medium"

dotnet restore "%ROOT%KamGorodPrototype\KamGorodPrototype\KamGorodPrototype.csproj" || goto fail
if not exist "%ROOT%analysis\checklist.txt" goto fail
"%ROOT%analysis\runtime\llama-server.exe" --version || goto fail

echo.
echo === 1/4 Окружение Python (transcriber\.venv) ===
if not exist "%PY%" goto venv_create
"%PY%" -c "%PYCHECK%" >nul 2>&1 && goto venv_ok
echo   окружение создано неподходящей версией Python — пересоздаю
rmdir /s /q "%VENV%" || goto fail
:venv_create
call :find_python || goto fail
echo   создаю окружение через: %BASEPY%
%BASEPY% -m venv "%VENV%" || goto fail
goto venv_done
:venv_ok
echo   уже есть
:venv_done

echo.
echo === 2/4 Зависимости (transcriber\requirements.txt) ===
"%PY%" -m pip install --disable-pip-version-check --quiet -r "%ROOT%transcriber\requirements.txt" || goto fail
echo   установлены

echo.
echo === 3/4 Модели Whisper (models\) ===
for %%M in (%MODELS%) do (
    call :get_model %%M || goto fail
)

echo.
echo === 4/4 Qwen3-14B Q4_K_M ===
"%PY%" "%ROOT%transcriber\prepare_qwen.py" || goto fail

echo Готово. Можно открывать KamGorodPrototype\KamGorodPrototype.slnx и запускать,
echo или собрать пакет для заказчика: build.bat
endlocal
exit /b 0

:find_python
for %%V in (3.12 3.11 3.10) do (
    py -%%V-64 -c "%PYCHECK%" >nul 2>&1 && (set "BASEPY=py -%%V-64" & exit /b 0)
)
python -c "%PYCHECK%" >nul 2>&1 && (set "BASEPY=python" & exit /b 0)
echo [ОШИБКА] Не найден 64-битный Python 3.10–3.12. Более новые версии не подходят.
echo          Установите: winget install Python.Python.3.12 и откройте консоль заново.
exit /b 1

:get_model
if exist "%ROOT%models\%1\config.json" if exist "%ROOT%models\%1\tokenizer.json" if exist "%ROOT%models\%1\model.bin" (
    echo   %1 — уже есть
    exit /b 0
)
echo   %1 — скачивание с Hugging Face...
"%PY%" -c "import sys; from huggingface_hub import snapshot_download; snapshot_download(sys.argv[1], local_dir=sys.argv[2])" Systran/faster-whisper-%1 "%ROOT%models\%1" || exit /b 1
exit /b 0

:fail
echo.
echo Подготовка прервана.
endlocal
exit /b 1
