## Запуск после клонирования

При обнаружении NVIDIA через `nvidia-smi` установщик пробует PyTorch CUDA 12.6 и при ошибке переходит на CPU. Для принудительного запуска на CPU задайте `$env:KAMGOROD_DEVICE = "cpu"` в PowerShell до установки и запуска. После обновления повторите `.\setup.bat` для установки зависимостей, включая psutil.

Для разработки под Windows x64 установите .NET SDK 10 и 64-битный Python 3.10–3.12. Из корня репозитория в PowerShell выполните:

```powershell
.\setup.bat
dotnet run --project .\KamGorodPrototype\KamGorodPrototype\KamGorodPrototype.csproj
```

Первый запуск setup требует Git и интернета. Устанавливаются CPU-версия GigaAM-v4 RNN-T, VAD, FFmpeg, модели разделения голосов и модель Qwen2.5-3B-Instruct / Qwen2.5-14B-Instruct Q4_K_M. После подготовки распознавание работает локально. Результаты GigaAM сохраняются в output/GigaAM-v4-RNNT.

Для автономного пакета выполните `.\build.bat`. Сборка вызывает setup, пересоздаёт `build` и `dist`, включает GigaAM с VAD и FFmpeg, модели разделения голосов и Qwen 2.5 и создаёт `dist/Prototype.zip`.


Таскборд: https://pyrus.com/t#id389922073


Ссылки на таблицы:

Бриф проекта: https://docs.google.com/spreadsheets/d/1ygIUpZNdwX3IbgnqX8DUs1cPaloM4JwEKjqt1FWCGLQ/edit?gid=1484469263#gid=1484469263

Карта гипотез: https://docs.google.com/spreadsheets/d/1siF72Hu551qyu7eBWLxJFlKPNldgie-yxdzNaV2vkLw/edit?gid=804738608#gid=804738608

Паспорт прототипов: https://docs.google.com/spreadsheets/d/1_L0TWqEcE3brnqKpbR5RP6pb0INUrVVP72e4vfthpU4/edit?gid=1212395127#gid=1212395127

Сценарий взаимодействия: https://docs.google.com/document/d/1L-oTSI2mo2hipXRDRX6eyLuaJfALcmcRDtrONfB3p7o/edit?usp=sharing

Скоуп MVP: https://docs.google.com/spreadsheets/d/1JhLmHSWKE5zUIGD7dbCbm1TWv5vitaEL9o8hfS_LG6g/edit?gid=1200656113#gid=1200656113


Архитектура:
<img width="1288" height="948" alt="image" src="https://github.com/user-attachments/assets/78862270-6269-4c1b-8f60-590844d1fbe7" />
