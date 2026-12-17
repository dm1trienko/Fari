# Сборка Fari x64

## GitHub Actions

В исходном дереве есть `.github/workflows/windows.yml`. Workflow «Windows x64» запускается вручную, при изменениях компонентов Windows в pull request, в `main` и в ветках `windows/**`. Ручной запуск доступен, когда файл workflow есть в основной ветке.

На Ubuntu собираются FFmpeg и ffprobe под x64. eSpeak NG и SoX создают одну контрольную фразу для тестов, она не входит в итоговый комплект. Второе задание на Windows получает их вместе с исходным архивом, собирает Rust DLL, закрепленные модели и приложение .NET, запускает тесты, упаковывает и проверяет комплект в одноразовой учетной записи. Используются только права чтения содержимого репозитория. Workflow не выпускает релиз, не загружает настоящее аудио и не требует ключей подписи.

В успешном запуске открой `Fari-Windows-x64` в разделе Artifacts. Там находятся Setup, архив с готовой программой, отдельная диагностика аудио, исходники и `SHA256.txt`. Отдельный артефакт `Windows-UI-tests` содержит изображения с искусственными данными. Если в журнале нет системной службы звука или подходящего выхода, измерение приложения будет пропущено явно. Остальные проверки продолжаются. Микрофон runner не используется.

## Локальная сборка

Все команды выполняются из **корня дерева**, где находятся `Windows`, `Runtime` и `scripts`. Для сборки нужны .NET SDK, указанный в `Windows/global.json`, Python 3.13 в Windows или Python 3.9 и новее на Mac и доступ к сети для инструментов и пакетов. Программа использует Avalonia и WASAPI. SDK и Python на компьютере пользователя для запуска не нужны.

1. В Bash на Mac или Linux x64 выполни `bash Windows/Packaging/Media.sh .build/win/resources`. Скрипт проверяет контрольные суммы LLVM-MinGW и FFmpeg. Если архив уже есть в `vendor/ffmpeg`, будет использован он.
2. Если продолжаешь на другом компьютере, перенеси `.build/win/resources` и `.build/win/media/ffmpeg-*.tar.xz` в соответствующие папки дерева сборки. Остальные файлы компилятора и объекты FFmpeg не нужны.
3. На Windows x64 в PowerShell выполни следующие команды.

```powershell
python Windows/Packaging/TinyASR.py --output .build/win/resources --source .build/win/source/vendor/tinyasr
python Windows/Packaging/Build.py --test
python Windows/Packaging/NSIS.py
python Windows/Packaging/Bundle.py --makensis .build/win/tools/nsis-3.13/makensis.exe
python Windows/Packaging/Verify.py
```

При локальном запуске без контрольного WAV проверка синтезирует речь через Windows PowerShell и System.Speech. Если на системе нет голоса, укажи `FARI_SPEECH_WAV` с полным путем к тестовому моно WAV 48 кГц со словами. Не используй частные записи. Закрепленные данные tinyASR и GigaAM проверяются до упаковки. Веса GigaAM в установщик не входят.

На Mac с Apple Silicon можно выпустить тот же тип комплекта локально. Нужен также `makensis` из NSIS 3.13, доступный через PATH или параметр `--makensis`.

```sh
python3 Windows/Packaging/TinyASR.py --output .build/win/resources --source .build/win/source/vendor/tinyasr
python3 Windows/Packaging/Build.py
python3 Windows/Packaging/Bundle.py
python3 Windows/Packaging/Verify.py
```

`Build.py` восстанавливает пакеты в locked mode, компилирует с ошибкой при предупреждениях и публикует отдельные самодостаточные файлы для Windows в `.build/win/release`. Тестовые программы не попадают в установщик. `Bundle.py` берет из компиляции только перечисленные файлы, добавляет лицензии, исходные материалы и контрольные суммы. `Verify.py` проверяет содержимое, не устанавливая программу. Флаг `--runner-test` доступен только на одноразовых GitHub-hosted Windows runners.

Архив с исходниками Windows содержит код, необходимый для выпуска приложения. Если сборка выполнена из полного репозитория, в архив также включены файлы Swift для проверки обмена библиотеками `Windows/Tests/Interop`. Для отдельной проверки качества речи с `--swift` нужен полный проект Mac.

Локальные результаты находятся в `dist/windows-<версия>`. Сборка без сертификата Authenticode предназначена для проверки. При проблемах с видеодрайвером можно установить переменную окружения `FARI_SOFTWARE_RENDERING=1` перед запуском. Для обновления меняй версию в `Windows/Directory.Build.props` и `Windows/App/app.manifest` одновременно. Не добавляй в Git пользовательские данные, ключи подписи, кэш моделей, `bin`, `obj` и `.build`.
