# Switchium-iOS — установка на iPhone 17 Pro Max, личный сертификат, JIT и прошивка

`Switchium-iOS` — форк [Quancore21/Meliora](https://github.com/Quancore21/Meliora) (на базе `MeloVertex` → `MeloNX` → `Ryujinx`, лицензия **AGPL-3.0**, см. [LICENSE.txt](../LICENSE.txt) и [NOTICE.md](../NOTICE.md)), адаптированный под **iPhone 17 Pro Max (iOS 26+ TXM JIT, 120 Hz ProMotion)**.

## Что добавлено в форке `Switchium-iOS`

- **Безопасный импорт архивов (`SafeZIPInspector`)**: предпроверка Central Directory (ZIP + ZIP64), защита от path traversal (`../`), zip-бомб (>100×) и нехватки свободного места до распаковки прошивки; автоматическое исключение локальных папок (`system/`, `bis/`, `roms/`, `mods/`, `games/`) из **iCloud Backup** (`isExcludedFromBackupKey = true`).
- **Анализ конфликтов модов (`ModConflictAnalyzer`)**: индексация LayeredFS (`romfs/` + `exefs/`) в менеджере модов с выводом конфликтующих путей и побеждающего мода.
- **Честная диагностика и экспорт логов (`SwitchiumDiagnosticsSheet` + `SwitchiumLogSanitizer`)**: live-проверка JIT, `CS_DEBUGGED`, TXM (`brk #0x69`), `get-task-allow`, `increased-memory-limit`, `extended-virtual-addressing`, Jetsam-памяти, `Memory Governor`, копирование StikDebug JS-скрипта и экспорт логов с автоматической очисткой от ключей, токенов и локальных путей.
- **Прозрачная проверка сертификата в `SetupView`**: вместо старого баннера показывается фактический статус прав подписи и разница между личным Development-сертификатом (`get-task-allow`) и Distribution-сертификатом.
- **Полная русская и английская локализация (`Localizable.xcstrings`)**, выбор темы оформления (**System / Light / Dark / OLED Dark** с контрастом WCAG AA ≥ 4.5:1), безопасная обработка Liquid Glass на iOS 26+ и `AVAudioSession` (`.playback` + восстановление после прерываний).
- **Бэкпорт `ContentManager` (`TryAdd`)** из актуального `Ryubing` для предотвращения падений на пакетах прошивки с дублирующимися записями `TitleId`.
- **Устранение крашей, утечек памяти и дедлоков ядра/iOS (аудит стабильности):**
  - Корректное освобождение GPU-контекста (`DisposeGpu()`) и потоков `ThreadedRenderer` при выходе из игры (устранена утечка сотен МБ–2+ ГБ памяти MoltenVK/Vulkan между запусками, без двойного `vkDestroySurfaceKHR`).
  - Синхронизированная пауза GPU/Metal при сворачивании и блокировке экрана (`SetPaused` + дренаж очереди без остановки компилятора шейдеров) и разблокировка `_pauseEvent` при выходе (без дедлока и background Metal краша).
  - Защита `BufferHolder.GetData` (`TryIncrementReferenceCount` + `finally` для `ReaderWriterLockSlim`), guard в `DisplayErrorAppletDialog` на iOS, исправление `GetGameInfo` (ExeFS `main.npdm`, границы `.nro`, hex `SaveDataOwnerId`, закрытие `FileHandle`/NSP-потоков) и `ContentManager` (устранение двойной буферизации SHA-256, защита от `..`, `__MACOSX/`, очистка `temp/`, немедленный вывод ошибок `MissingKeyException`).
  - Кнопка **«Назад в библиотеку»** в `JITPopover`, проверка готовности JIT в `LaunchGameHandler`, отказ от `[unowned self]` при отключении геймпадов, потокобезопасные `Alerts` / `RumbleController` / `ControllerManager` / `BaseController+Motion`, восстановление `AVAudioSession` при подключении/отключении AirPods и добавлен **`PrivacyInfo.xcprivacy`**.
- **`Info.plist`**: `CADisableMinimumFrameDurationOnPhone = true` (120 Hz ProMotion), `UIFileSharingEnabled = true`, `LSSupportsOpeningDocumentsInPlace = true`, `CFBundleDocumentTypes` для `.nsp`, `.xci`, `.nro`.

## Сводка аудита локальных наработок и ориентиров

| Источник | Что внутри | Решение |
| --- | --- | --- |
| `свич/Core` (Дерево A) | Учебный C++23 A64-интерпретатор (~21 класс опкодов, без FP/NEON/Vulkan/Horizon HLE, только 3 тестовых 12 КБ `.nro`) | Не подходит для коммерческих игр; заменено боевым ядром `.NET 8 NativeAOT` + `ARMeilleure` JIT + `MoltenVK` |
| `свич/Launcher` (Дерево B) | Дубль `Runtime/`, базовое чтение central directory без ZIP64 и установки прошивки, нет `.entitlements` и `UIFileSharingEnabled` | Требования безопасности импорта и чистого `.ipa` реализованы в `Switchium-iOS` |
| `scratch/SwitchiumLauncher` (Дерево C) | Чистая SwiftUI-архитектура: `SafeZIPInspector`, `ModConflictAnalyzer`, 256 RU+EN ключей, Light/Dark/OLED (WCAG AA), но без ядра эмулятора | Ключевые модули (`SafeZIPInspector`, `ModConflictAnalyzer`), RU+EN словарь, OLED-тема и UX диагностики портированы в `Switchium-iOS` |
| **Meliora `v0.0.8`** *(основа)* | Ядро MeloNX/Ryujinx, 60 FPS в Super Mario Odyssey на iPhone 17, фикс TXM JIT `0x7000000000`, патч клавиатуры `0x5A` для FW `20.0.0+`, Memory/Adaptive Governor | Взято за основу `PRO100TIMKA/Switchium-iOS` (`AGPL-3.0`) |
| **Eden / `eden-ios`** *(R&D-ориентир)* | Официального iOS-порта Eden нет; сторонний `kiddreads/eden-ios` пока собирает только C++ ядро в CI без подтверждённого запуска игр | Использованы UX-идеи (карточки диагностики, конфликты модов, RU/EN), без замены рабочего ядра Meliora |

## Совместимость `LibHac 0.19.0` и `Firmware 23.5.0` (фактический аудит)

Аудит исходников **`LibHac 0.19.0`** (`cd4004af`) против актуального **`Ryubing/LibHac`** (`0.21.0-alpha.133`) и таблицы `KB_FIRMWARE_VERSION` в **`Lockpick_RCM v2.0.1`** показал:
- В `LibHac 0.19.0` размер таблицы ключей **`KeySet.KeyRevisionCount = 0x20`** (32 слота: `master_key_00`..`master_key_1f`, `key_area_key_*_00..1f`, `titlekek_00..1f`). Ревизия прошивки `23.0.0` соответствует индексу `22` (`0x16`), что помещается в 32 слота **при условии**, что ваш локальный `prod.keys` явно содержит все `master_key_00..16` (т.к. встроенная таблица обратного вывода `MasterKeyVectorsProd` в `0.19.0` покрывает только `0x00..0x10`).
- Замена `LibHac 0.19.0` на `Ryujinx.LibHac 0.21.0-alpha` не выполнялась, так как она ломает API `Ryujinx.HLE` и требует сторонний NuGet-фид + нативную обёртку `ZstdSharp.Zbic`. Вместо этого в `ContentManager.cs` безопасно бэкпортирован `TryAdd` из `Ryubing`.
- **Честный статус `Firmware 23.5.0`:** на реальном устройстве **не проверена**. Поскольку HLE-сервисы Meliora основаны на ветке Ryujinx с патчем клавиатуры `20.0.0+`, прошивка `23.5.0` может не пройти `VerifyFirmwarePackage` или потребовать новые Horizon-сервисы. При ошибках включите в настройках **«Игнорировать отсутствующие сервисы HOS»** либо используйте проверенную пару **`Firmware 19.0.1 / 20.x + prod.keys`**.

## Какой `.ipa` выбрать для личного сертификата

GitHub Actions (`.github/workflows/ios.yml`) собирает два **чистых (unsigned)** файла без ключей, прошивки и игр:

1. **`Switchium-<ver>-extended-va.ipa`** *(рекомендуется, если ваш личный сертификат / provisioning profile поддерживает `extended-virtual-addressing`)*:
   - `get-task-allow`
   - `com.apple.developer.kernel.increased-memory-limit`
   - `com.apple.developer.kernel.extended-virtual-addressing`
2. **`Switchium-<ver>.ipa`** *(универсальный вариант)*:
   - `get-task-allow`
   - `com.apple.developer.kernel.increased-memory-limit`

> **Критично при подписи (Feather / PlumeImpactor / Sideloadly / SideStore / AltStore / Xcode):**
> - Используйте **личный Development-сертификат**, сохраняющий `get-task-allow` и `increased-memory-limit` (а для `-extended-va.ipa` — и `extended-virtual-addressing`).
> - Distribution-сертификаты **без `get-task-allow`** не позволяют **StikDebug** подключиться к процессу для активации JIT.
> - После запуска откройте **Настройки → JIT, права подписи и диагностика**, чтобы сразу проверить фактические entitlements на устройстве.

## Установка, JIT и локальный импорт (iPhone 17 Pro Max, iOS 26+)

1. Скачайте артефакт `switchium-ios-ipa` из последнего зелёного прогона **Actions → Build Switchium iOS IPA** (или из **Releases**) и сверьте SHA-256 по `SHA256SUMS.txt`.
2. Подпишите и установите выбранный `.ipa` через **Feather / PlumeImpactor / Sideloadly / SideStore / AltStore / Xcode**, не вырезая entitlements.
3. Включите **Режим разработчика** в Настройках iOS → Конфиденциальность и безопасность.
4. Установите **LocalDevVPN** и **StikDebug**, однократно создайте файл сопряжения `.mobiledevicepairing` через `idevice_pair` или `iLoader`.
5. Перед запуском игры включите **LocalDevVPN**, активируйте JIT для **Switchium** через **StikDebug** (на iPhone 17 Pro Max с TXM StikDebug использует встроенный обработчик JIT26 + `BreakpointJIT.framework`).
6. Перенесите свои локальные файлы `prod.keys` (извлечённый из архива) и `Firmware.zip` на iPhone в приложение **«Файлы» → На iPhone → Switchium** и импортируйте их на экране **Setup** (файлы проверяются `SafeZIPInspector` и не копируются в iCloud Backup).

## Лицензия и благодарности

- Базовый проект: [Quancore21/Meliora](https://github.com/Quancore21/Meliora) (**AGPL-3.0**)
- Вышестоящие проекты: `MeloVertex` → `MeloNX` → `Ryujinx`
- Все модификации `Switchium-iOS` распространяются на условиях **GNU AGPL-3.0** ([LICENSE.txt](../LICENSE.txt), [NOTICE.md](../NOTICE.md)).
