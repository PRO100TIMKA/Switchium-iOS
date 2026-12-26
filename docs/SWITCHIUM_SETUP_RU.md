# Switchium-iOS — установка на iPhone 17 Pro Max, личный сертификат, JIT и прошивка

`Switchium-iOS` — форк [Quancore21/Meliora](https://github.com/Quancore21/Meliora) (на базе `MeloVertex` → `MeloNX` → `Ryujinx`, лицензия **AGPL-3.0**, см. [LICENSE.txt](../LICENSE.txt) и [NOTICE.md](../NOTICE.md)), собранный под **iPhone 17 Pro Max (iOS 26+ TXM JIT)** с включённой поддержкой **120 Hz ProMotion** (`CADisableMinimumFrameDurationOnPhone`) и системного открытия файлов `.nsp` / `.xci` / `.nro` (`CFBundleDocumentTypes`).

## Почему выбрано ядро Meliora (MeloNX/Ryujinx)

Аудит локальных наработок показал:

| Источник | Что было внутри | Решение |
| --- | --- | --- |
| `свич/Core` | Учебный C++23 A64-интерпретатор (~21 класс опкодов, без FP/NEON/Vulkan/Horizon HLE, только 3 тестовых 12 КБ `.nro`) | Не подходит для коммерческих игр; заменён на реальное ядро `.NET NativeAOT` + `ARMeilleure` JIT + `MoltenVK` |
| `свич/Launcher` | Дубль `Runtime/` (разошедшийся по `Content.hpp`), мета-проверка ZIP без установки прошивки, нет `.entitlements`, нет `UIFileSharingEnabled` | Учтены требования к импорту/безопасности; в форке уже есть рабочий установщик прошивки, `UIFileSharingEnabled` и `ldid`-проверка entitlements |
| `scratch/SwitchiumLauncher` | Чистая Swift 6 оболочка с RU/EN-локами и `SafeZIPInspector`, но без эмуляционного ядра (только «Открыть в…») | Использовано как ориентир по UX, документам и требованиям безопасности; добавлены `CADisableMinimumFrameDurationOnPhone`, `CFBundleDocumentTypes` (`.nsp`/`.xci`/`.nro`) и CI-защита от утечек ключей |
| **Meliora v0.0.8** *(выбранная база)* | Реальное ядро MeloNX/Ryujinx, проверенное на iPhone 17 (60 FPS в Super Mario Odyssey), фикс краша TXM JIT `0x7000000000`, фикс клавиатуры для прошивок 20.0.0+, готовый CI `macos-26` / Xcode 26 | **Взято за основу форка `PRO100TIMKA/Switchium-iOS`** |

## Какой `.ipa` выбрать для личного сертификата

GitHub Actions (`.github/workflows/ios.yml`) собирает два **чистых (unsigned)** файла без ключей, прошивки и игр:

1. **`Switchium-<ver>-extended-va.ipa`** *(рекомендуется, если ваш личный сертификат / provisioning profile включает `extended-virtual-addressing`)* — содержит:
   - `get-task-allow`
   - `com.apple.developer.kernel.increased-memory-limit`
   - `com.apple.developer.kernel.extended-virtual-addressing`
2. **`Switchium-<ver>.ipa`** *(универсальный вариант)* — содержит:
   - `get-task-allow`
   - `com.apple.developer.kernel.increased-memory-limit`

> **Важно при подписи (Feather / Sideloadly / PlumeImpactor / AltStore / SideStore):** убедитесь, что инструмент подписи **сохраняет** entitlements `get-task-allow` и `increased-memory-limit` (а для `-extended-va.ipa` — ещё и `extended-virtual-addressing`). Если ваш личный сертификат является distribution-сертификатом **без** `get-task-allow`, StikDebug не сможет подключить JIT (в `SetupView.swift` апстрим отдельно предупреждает о проблемах сертификатов без нужных прав).

## Установка и включение JIT (iPhone 17 Pro Max, iOS 26+)

1. Скачайте артефакт `switchium-ios-ipa` из последнего успешного запуска **Actions → Build Switchium iOS IPA** (проверьте SHA-256 по `SHA256SUMS.txt`).
2. Подпишите и установите `.ipa` через **Feather** / **PlumeImpactor** / **Sideloadly** / **SideStore** / **AltStore**.
3. Установите **StikDebug** и **LocalDevVPN**, разово создайте файл сопряжения `.mobiledevicepairing` через `idevice_pair` или `iLoader`.
4. Перед запуском игры включите **LocalDevVPN**, откройте **StikDebug** и активируйте JIT для **Switchium** (поддержка TXM iOS 26 / `BreakpointJIT.framework` уже встроена).

## Локальный импорт прошивки и ключей (СТРОГО на устройстве)

- **В репозиторий, GitHub Actions и внутрь `.ipa` никогда не добавляются `prod.keys`, `title.keys`, прошивка и игры.**
- Перенесите свои файлы (`prod.keys` и `Firmware.zip`, снятые с вашей собственной консоли) на iPhone в приложение «Файлы» (доступна папка Switchium благодаря `UIFileSharingEnabled = true`) и импортируйте их на экране первичной настройки (**Setup**) или в настройках.
- **Важно по Firmware `23.5.0`:** сборка использует пакет **`LibHac 0.19.0`** (плюс патч клавиатуры для прошивок `20.0.0+`). Перед использованием самых новых версий (`23.5.0` и новее) проверьте, совпадают ли ключи (`prod.keys`) с версией прошивки и не сообщает ли `LibHac` о неизвестной ревизии ключей (`key generation`). При ошибке чтения новых ревизий ключей используйте более раннюю стабильную пару `Firmware + prod.keys`, совместимую с вашей версией `LibHac`/MeloNX.

## Авторы и лицензия

- Оригинальный проект: [Quancore21/Meliora](https://github.com/Quancore21/Meliora) (**AGPL-3.0**)
- Вышестоящие проекты: `MeloVertex` → `MeloNX` → `Ryujinx`
- Все изменения форка `Switchium-iOS` распространяются на условиях **AGPL-3.0**.
