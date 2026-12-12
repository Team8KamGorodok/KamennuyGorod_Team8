@echo off
chcp 65001 >nul
setlocal

set "ROOT=%~dp0"
set "VENV=%ROOT%transcriber\.venv-gigaam"
set "PY=%VENV%\Scripts\python.exe"

set "PYCHECK=import sys, struct; sys.exit(0 if (3, 10) <= sys.version_info[:2] <= (3, 12) and struct.calcsize('P') == 8 else 1)"


dotnet restore "%ROOT%KamGorodPrototype\KamGorodPrototype\KamGorodPrototype.csproj" || goto fail
if not exist "%ROOT%analysis\checklist.txt" if exist "%ROOT%.git" (
    echo Восстановление analysis\checklist.txt из индекса Git...
    git -C "%ROOT%." checkout-index -- analysis/checklist.txt
)
for %%F in ("analysis\checklist.txt" "analysis\runtime\llama-server.exe") do (
    if not exist "%ROOT%%%~F" (
        echo [ОШИБКА] Отсутствует файл "%ROOT%%%~F"
        echo Проверьте полноту копии проекта и доступность файлов OneDrive.
        goto fail
    )
)
echo Проверка запуска "%ROOT%analysis\runtime\llama-server.exe"
"%ROOT%analysis\runtime\llama-server.exe" --version
if not "%errorlevel%"=="0" (
    echo [ОШИБКА] llama-server.exe завершился с кодом %errorlevel%.
    echo Проверьте DLL в analysis\runtime и наличие Microsoft Visual C++ Redistributable x64.
    goto fail
)

echo.
echo === 1/4 Окружение Python (transcriber\.venv-gigaam) ===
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
if /i "%KAMGOROD_DEVICE%"=="cpu" goto torch_cpu
nvidia-smi -L >nul 2>&1 || goto torch_cpu
echo Installing PyTorch CUDA 12.6...
"%PY%" -m pip install torch==2.8.0+cu126 torchaudio==2.8.0+cu126 --index-url https://pytorch.org || goto torch_cpu
"%PY%" -c "import torch, torchaudio; torch.ones(1, device='cuda')" >nul 2>&1 && goto torch_ready
:torch_cpu
echo Installing PyTorch CPU...
"%PY%" -m pip install torch==2.8.0+cpu torchaudio==2.8.0+cpu --index-url https://pytorch.org || goto fail
:torch_ready
"%PY%" -m pip install --disable-pip-version-check --quiet -r "%ROOT%transcriber\requirements.txt" || goto fail
"%PY%" -m pip install --disable-pip-version-check --quiet openpyxl || goto fail
echo   установлены

echo.
echo === 3/4 GigaAM-v4 RNNT + VAD + diarization ===
"%PY%" "%ROOT%transcriber\prepare_gigaam.py" || goto fail

"%PY%" "%ROOT%transcriber\prepare_speakers.py" || goto fail

echo === 4/4 Qwen2.5-3B-Instruct / Qwen2.5-14B-Instruct Q4_K_M ===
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


:fail
echo.
echo Подготовка прервана.
endlocal
exit /b 1
