# Обновления Fari

Для Windows x86 и x64 действует [отдельный процесс сборки и проверок](Windows/BUILD.md). Установщик и ZIP для Windows не входят в appcast. Инструкции ниже относятся к macOS.

Fari читает [appcast последнего стабильного релиза](https://github.com/dm1trienko/Fari/releases/latest/download/appcast.xml). Appcast ссылается на DMG конкретного тега. Репозиторий и оба файла должны открываться без входа в GitHub.

Перед выпуском подними `CFBundleShortVersionString` и числовой `CFBundleVersion` в `Info.plist`. Тег совпадает с версией приложения, например `v0.7.2`. Номер сборки должен быть выше всех выпущенных сборок с тем же идентификатором приложения. В частности, первый стабильный выпуск после `v0.7.1-preview` должен иметь номер выше номера этой preview, чтобы Sparkle предложила обновление людям, установившим ее вручную. Закоммить изменения до сборки.

## GitHub Actions

Стабильный выпуск по умолчанию использует постоянный сертификат Fari. Добавь три секрета Actions в `dm1trienko/Fari`.

- `FARI_PROJECT_SIGNER_P12_BASE64` содержит зашифрованный `.p12` постоянного сертификата Fari и его приватного ключа в base64.
- `FARI_PROJECT_SIGNER_P12_PASSWORD` содержит пароль экспорта `.p12` в одну строку.
- `SPARKLE_PRIVATE_KEY` содержит экспортированный 32-байтовый ключ Sparkle в base64. Его открытая часть должна совпадать с `SUPublicEDKey` в `Info.plist`. Для экспорта есть `generate_keys --account Fari -x ПУТЬ`.

Отпечаток SHA-256 публичного сертификата в DER закреплен в `scripts/fari-project-signer.sha256`. Храни резервные копии обоих приватных ключей отдельно. Не пересоздавай сертификат при переезде на другой Mac. Смена сертификата меняет идентичность Fari для разрешений macOS. Перед миграцией проверь обновление с предыдущего публичного выпуска и выдачу разрешений после него.

Файл можно перевести в base64 без вывода ключа в терминал.

```bash
base64 -i /путь/к/файлу | pbcopy
```

Запусти **Actions → Prepare Fari release → Run workflow** на основной ветке и оставь `signing=project`. Тег можно оставить пустым. Тогда его возьмут из `Info.plist`. В поле `notes` можно передать Markdown с изменениями.

Workflow проверяет сертификат, подписи приложения, вложенного кода и DMG. Закрытый ключ использует одноразовую связку ключей GitHub runner. Sparkle подписывает готовый DMG и appcast. Сборка останавливается, если обязательных учетных данных нет или подпись неверна. У сертификата Fari нет нотариализации Apple. При первом запуске macOS может попросить подтверждение в «Конфиденциальность и безопасность». Это также указано в описании релиза.

После успешного запуска проверь в **Releases** черновик с Universal DMG и `appcast.xml`. GitHub привяжет его к точному коммиту запуска. Публикация как **Latest** выполняется вручную.

## Переход на Developer ID

Для подготовки Developer ID добавь секреты `FARI_DEVELOPER_ID_P12_BASE64`, `FARI_DEVELOPER_ID_P12_PASSWORD` и `FARI_NOTARY_KEY_P8_BASE64`. Последний содержит `.p8` командного ключа App Store Connect в base64. Укажи переменные Actions `FARI_DEVELOPER_TEAM_ID`, `FARI_NOTARY_KEY_ID` и `FARI_NOTARY_ISSUER_ID`. Сохрани ключ Sparkle от существующих установок. [Ключи API App Store Connect](https://developer.apple.com/documentation/AppStoreConnectAPI/creating-api-keys-for-app-store-connect-api)

Для перевода стабильного канала установи переменную Actions `FARI_STABLE_SIGNING=developer-id` и выбери `signing=developer-id` при запуске. Оставь переменную включенной после перехода. Если Developer ID или ключ нотариализации пропадет, workflow завершится ошибкой. Apple заверяет приложение до упаковки, затем заверяет DMG. Sparkle подписывает DMG после прикрепления обоих билетов. [Нотариализация и stapling в Apple](https://developer.apple.com/documentation/security/customizing-the-notarization-workflow/)

## Локальный стабильный выпуск

Для подписи Fari используй разблокированную связку проекта и ее SHA-1 идентификатор. Скрипт проверит SHA-256 сертификата по закрепленному отпечатку. Для запуска Sparkle нужен аккаунт Keychain `Fari`, для черновика нужен авторизованный `gh`.

```bash
FARI_PROJECT_SIGN_IDENTITY=SHA1_СЕРТИФИКАТА \
  FARI_PROJECT_SIGNER_KEYCHAIN="$HOME/Library/Application Support/Fari/Release Signing/Fari.keychain-db" \
  scripts/release.sh prepare v0.7.2 --build
scripts/release.sh draft dist/release-v0.7.2
```

Для Developer ID вместо переменных подписи Fari укажи `TINYDICTATION_CODESIGN_IDENTITY` и `FARI_DEVELOPER_TEAM_ID`, задай `FARI_STABLE_SIGNING=developer-id` при подготовке и загрузке и добавь к `prepare` флаги `--signing developer-id --notary-profile Fari-release`. Если передаешь `--dmg PATH` с Developer ID, билет уже должен быть прикреплен к приложению внутри образа. При сборке вне чистого Git checkout передай полную SHA исходного коммита через `draft --target`.

Каталог с `release.json` хранит хэши подготовленных файлов. При повторном запуске совпадающие файлы пропускаются. Если файл черновика отличается, загрузка останавливается. После подписи Sparkle любые изменения DMG или appcast требуют заново подготовить выпуск.

## Локальная preview

Для ad hoc используй отдельный черновик prerelease. Он получает тег вида `v0.7.1-preview`. В него загружается только DMG. Такой выпуск не меняет стабильный appcast.

```bash
FARI_RELEASE_OUTPUT_DIR=dist/preview scripts/release.sh prepare v0.7.1 --ad-hoc --build
scripts/release.sh draft dist/preview/release-v0.7.1 --preview
```

На новом Mac восстанови тот же сертификат из зашифрованной резервной копии командой `scripts/prepare-project-signer.py restore /путь/к/Fari.recovery.p12`. Введи пароль резервной копии по запросу. Скрипт проверит сертификат по опубликованному отпечатку до сохранения в Связку ключей.
