## Запуск после клонирования

Для разработки под Windows x64 установите .NET SDK 10 и 64-битный Python 3.10–3.12. Из корня репозитория в PowerShell выполните:

```powershell
.\setup.bat
dotnet run --project .\KamGorodPrototype\KamGorodPrototype\KamGorodPrototype.csproj
```

Первый запуск setup требует интернета. Скрипт готовит Python-окружение, Whisper small и medium и загружает Qwen3-14B Q4_K_M в `analysis/models` (9 ГБ). Движок llama.cpp и чек-лист входят в репозиторий. Приложение само запускает локальный сервер. Для подготовки только Whisper small вместе с Qwen используйте `.\setup.bat small`.

Для автономного пакета выполните `.\build.bat`. Сборка вызывает setup, пересоздаёт `build` и `dist`, включает все установленные Whisper-модели и Qwen и создаёт `dist/Prototype.zip`. Учитывайте место под исходные модели, распакованный пакет и архив. Заказчик распаковывает архив целиком и запускает `KamGorodPrototype.exe`.


Таскборд: https://pyrus.com/t#id389922073


Ссылки на таблицы:

Бриф проекта: https://docs.google.com/spreadsheets/d/1ygIUpZNdwX3IbgnqX8DUs1cPaloM4JwEKjqt1FWCGLQ/edit?gid=1484469263#gid=1484469263

Карта гипотез: https://docs.google.com/spreadsheets/d/1siF72Hu551qyu7eBWLxJFlKPNldgie-yxdzNaV2vkLw/edit?gid=804738608#gid=804738608

Паспорт прототипов: https://docs.google.com/spreadsheets/d/1_L0TWqEcE3brnqKpbR5RP6pb0INUrVVP72e4vfthpU4/edit?gid=1212395127#gid=1212395127

Сценарий взаимодействия: https://docs.google.com/document/d/1L-oTSI2mo2hipXRDRX6eyLuaJfALcmcRDtrONfB3p7o/edit?usp=sharing

Скоуп MVP: https://docs.google.com/spreadsheets/d/1JhLmHSWKE5zUIGD7dbCbm1TWv5vitaEL9o8hfS_LG6g/edit?gid=1200656113#gid=1200656113


Архитектура:
<img width="1288" height="948" alt="image" src="https://github.com/user-attachments/assets/78862270-6269-4c1b-8f60-590844d1fbe7" />
