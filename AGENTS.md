# AGENTS.md

Правила и ориентиры для ИИ-агентов, работающих с репозиторием **BirdCam**.
Читать перед любыми изменениями кода, настроек или документации.

## 1. Что это за проект

BirdCam — Windows-приложение (WPF, .NET 10) для наблюдения за птицами у кормушки
через камеру Xiaomi C200:

- видео приходит по RTSP от локального [go2rtc](https://github.com/AlexxIT/go2rtc);
- кадры обрабатываются YOLO-моделью в ONNX Runtime (DirectML/CPU);
- найденные птицы складываются в датасет (изображение + YOLO-разметка + кроп);
- события и файлы хранятся в SQLite;
- фото/видео могут отправляться в Telegram;
- на вкладке «Справочник» виды добавляются по ссылке на Википедию (рус/англ
  название, фото, описание) и хранятся в `species/species.json`;
- на вкладке «Разметка» кропы раскладываются по английским папкам видов;
- на вкладке «Классификатор» обучается EfficientNet-B2 и устанавливается как
  второй этап — классификатор вида;
- «Обучение YOLO» — отдельная опциональная вкладка только для детектора;
- go2rtc запускается и останавливается вместе с приложением.

Пользовательский интерфейс и сообщения — на русском, код и имена — на английском.

## 2. Быстрый старт

```powershell
dotnet build BirdCam.slnx
dotnet test BirdCam.Tests/BirdCam.Tests.csproj
dotnet run --project BirdCam.UI
```

Требования:

- Windows 10/11, .NET 10 SDK;
- ffmpeg (winget-версия находится автоматически, путь можно задать в настройках);
- go2rtc (`go2rtc.exe`; приложение умеет запускать его само);
- ONNX-модель в `models/` — веса в репозиторий не коммитятся;
- для обучения — Python 3.12/3.13 с `ultralytics`, `onnx`, `onnxslim`, `onnxruntime`,
  `timm`, `scikit-learn`, `onnxscript` (`.tools\venv` или `training\venv`;
  путь можно задать в настройках);
- для GPU AMD — ROCm-сборка PyTorch в `.tools\rocm-venv`:
  `torch[device-gfx1101]` из `https://stable.repo.amd.com/rocm/whl-next/`.

Данные и логи: `%LOCALAPPDATA%\BirdCam\`
(`settings.json`, `birdcam.db`, `media\`, `dataset\`, `training\`, `species\`, `models\`, `logs\`).

## 3. Структура решения

| Проект | Слой | Содержимое |
|---|---|---|
| `BirdCam.Domain` | Domain | сущности, enum'ы, `VideoFrame`, `BoundingBox`; без внешних зависимостей |
| `BirdCam.Application` | Application | интерфейсы, сценарии, настройки, letterbox/NMS, YOLO-разметка; без OpenCV/EF/Telegram |
| `BirdCam.Infrastructure` | Infrastructure | OpenCV, ONNX Runtime, EF Core + SQLite, ffmpeg, Telegram.Bot, go2rtc, запуск ultralytics, EfficientNet-B2, JSON-настройки, логи |
| `BirdCam.UI` | UI | WPF + MVVM (CommunityToolkit.Mvvm), DI через Generic Host, страницы и ViewModels, вкладки справочника/разметки/классификатора |
| `BirdCam.Tests` | Tests | xUnit-тесты чистой логики (без камеры и сети), сплита датасета, справочника видов и разбора ONNX-метаданных |

Ключевые файлы:

- `BirdCam.UI/App.xaml.cs` — DI, старт/остановка go2rtc, запуск окна, CLI-режимы;
- `BirdCam.Infrastructure/Capture/OpenCvFrameSource.cs` — RTSP-захват;
- `BirdCam.Infrastructure/Detection/OnnxBirdDetector.cs` — ONNX + DirectML;
- `BirdCam.Infrastructure/Go2Rtc/Go2RtcManager.cs` — жизненный цикл go2rtc и автокоррекция IP камеры;
- `BirdCam.Infrastructure/Go2Rtc/XiaomiCameraConfigParser.cs` — разбор streams и выбор актуального IP из /api/xiaomi;
- `BirdCam.Application/Services/BirdWatcher.cs` — фоновая детекция и датасет;
- `BirdCam.Application/Services/TrainingService.cs` — сценарий обучения и установка модели;
- `BirdCam.Infrastructure/Training/TrainingDataService.cs` — аудит датасета и train/val;
- `BirdCam.Infrastructure/Training/UltralyticsTrainingRunner.cs` — Python-процесс обучения;
- `BirdCam.Infrastructure/Training/TrainingScript.cs` — встроенный `train.py`;
- `BirdCam.Infrastructure/Species/OnnxSpeciesClassifier.cs` — EfficientNet-B2 ONNX + DirectML;
- `BirdCam.Infrastructure/Species/SpeciesDatasetService.cs` — папки видов, сброс разметки и train/val;
- `BirdCam.Infrastructure/Species/SpeciesTrainingRunner.cs` — Python-обучение классификатора;
- `BirdCam.Infrastructure/Species/SpeciesTrainingScript.cs` — встроенный `species/train.py`;
- `BirdCam.Infrastructure/Species/SpeciesCatalogService.cs` — справочник в species.json;
- `BirdCam.Infrastructure/Species/SpeciesGalleryService.cs` — галерея вручную размеченных кропов;
- `BirdCam.Infrastructure/Species/SpeciesModelHistoryService.cs` — история версий классификатора;
- `BirdCam.Infrastructure/Wikipedia/WikipediaSpeciesClient.cs` — импорт вида из Википедии;
- `BirdCam.Application/Services/SpeciesTrainingService.cs` — сценарий видов;
- `BirdCam.UI/ViewModels/TrainingViewModel.cs` — вкладка «Обучение YOLO»;
- `BirdCam.UI/ViewModels/SpeciesCatalogViewModel.cs` — вкладка «Справочник»;
- `BirdCam.UI/ViewModels/SpeciesViewModel.cs` — вкладка «Разметка»;
- `BirdCam.UI/ViewModels/ClassifierViewModel.cs` — вкладка «Классификатор»;
- `BirdCam.UI/ViewModels/BirdGalleryViewModel.cs` — вкладка «Галерея птиц»;
- `BirdCam.UI/ViewModels/SettingsViewModel.cs` — сохранение настроек;
- `BirdCam.UI/Views/*.xaml` — страницы;
- `docs/training.md` — гайд по обучению детектора (локально, вручную, Colab);
- `docs/training-colab.ipynb` — готовый блокнот Colab;
- `docs/species.md` — гайд по разметке кропов и EfficientNet-B2.

## 4. Архитектурные правила

1. **Направление зависимостей только внутрь:**
   `UI → Infrastructure → Application → Domain`.
   Domain не ссылается ни на что; Application не знает про OpenCV, EF Core, Telegram.
2. Новые интерфейсы — в `BirdCam.Application/Abstractions`, реализации — в Infrastructure.
3. Оркестрация (сценарии) — в Application-сервисах; UI вызывает сервисы и команды,
   а не работает с БД/камерой напрямую.
4. Все настройки — через `ISettingsProvider` и `AppSettings`; значения по умолчанию
   задаются в `AppSettings`. Не читать конфиги напрямую из UI.
5. Использовать `ILogger<T>`, `TimeProvider`, `CancellationToken`; не блокировать UI-поток.
6. `VideoFrame` арендует буфер из пула — **всегда** освобождать (`using`/`Dispose`),
   не сохранять `Pixels` после освобождения.
7. В БД хранятся пути **относительно** корня хранилища; для файлов использовать
   `IFileStorage`, а не `File.*` напрямую из UI.
8. go2rtc: останавливать только тот процесс, который запустило приложение.
   Внешний go2rtc не убивать. Перед запуском проверять API `http://127.0.0.1:1984/api`.
9. Детектор поддерживает стандартный экспорт YOLOv8/v11/v26 с выходом
   `[1, 4 + classes, N]`. Экспорт `nms=False` (`[1, 300, 6]`) не поддерживается.
   Класс птицы задаётся настройкой `BirdClassIds` (COCO — `14`, своя модель — обычно `0`).
10. Датасет: класс `0 = bird`, координаты нормализованы; кропы — для классификатора видов.
11. Обучение: `TrainingDataService` делает сплит по времени (последние
    `ValidationPercent` кадров — val), пропускает файлы без рамок и пишет
    `data.yaml` **без `path`** + относительные `./images/...` в `train.txt`/`val.txt`.
    Так датасет переносим и работает в Colab. Не возвращать абсолютные пути.
12. Python-процесс обучения запускается только через `ITrainingRunner`, с рабочей
    папкой `training`, `TQDM_DISABLE=1`, UTF-8 stdout и прогрессом по строкам
    `BIRDCAM:{json}`. Отменять/закрывать процесс нужно kill'ом дерева; при выходе
    приложения runner убивает только свой процесс.
13. Python ищется в настройках, `training/venv`, `training/rocm-venv`, `.tools/rocm-venv`,
    `.tools/venv` (вверх по дереву от exe), PATH и `py -3.13`. GPU-окружение
    предпочтительнее CPU; не хардкодить путь к `.tools`.
14. Классификатор вида — второй этап после детектора: `ISpeciesClassifier`
    (`OnnxSpeciesClassifier`) получает `VideoFrame` + `BoundingBox`, делает кроп
    с `Expand(0.15)`, resize 260×260, ImageNet-нормализацию и softmax. Вход
    модели — `[1,3,260,260]`, выход — `[1,N]` логитов; порог — `Species.ConfidenceThreshold`.
    Классы в ONNX — английские папки; `OnnxSpeciesClassifier` сопоставляет их
    со справочником и отдаёт русское название в `SpeciesPrediction`.
15. Данные видов: `species/species.json` (справочник), `species/images` (фото),
    `species/crops/<english_folder>` (разметка), `species/unlabeled` (очередь),
    `species/dataset/train|val` (сплит), `species/runs`, `species/logs`.
    Минимум 2 вида и 10 кропов на вид; `EfficientNet-B2` обучается через
    `SpeciesTrainingRunner`/`SpeciesTrainingScript.cs` на timm.
16. ONNX классификатора должен быть **одним файлом**: после `torch.onnx.export`
    `train.py` делает `onnx.save_model(..., save_as_external_data=False)` и удаляет
    `best.onnx.data`. Имена классов пишутся в metadata `names` и `labels.json`.
    Экспортировать с `opset_version=18`: 17 ниже доступного и даёт
    fallback/traceback в логе.
17. Детектор для сбора видов должен быть видонезависимым (COCO `yolo26m`, класс `14`
    или bird-детектор). Одноклассовая модель «синица» не увидит другие виды;
    не обещать multi-class сбор с ней.
18. Справочник видов — `ISpeciesCatalog`/`SpeciesCatalogService` в JSON, без
    изменения схемы EF. Импорт из Википедии — `IWikipediaSpeciesLookup`
    (`WikipediaSpeciesClient`), только по явной кнопке в UI; результат обязательно
    показывается в форме, пользователь правит и сохраняет.
19. Папки видов всегда латиницей (`SpeciesNaming.Slugify`). Переименование папки
    в справочнике должно переносить `species/crops/<old>` и фото; не оставлять
    две папки с одним видом.
20. «Сброс разметки» возвращает все файлы из `species/crops/**` в
    `species/unlabeled`, удаляет пустые папки и `species/dataset`; справочник
    и фото не трогает.
21. IP Xiaomi-камеры может измениться после перезагрузки роутера. `Go2RtcManager`
    при старте и в `EnsureAvailableAsync` (раз в минуту) обязан:
    прочитать `/api/config`, найти `streams.<name>` Xiaomi-источник, запросить
    `/api/xiaomi?id=…&region=…`, сопоставить `did`, заменить только хост в URL
    и вызвать `PUT /api/streams?name=…&src=…`. Токен и URL с секретами не логировать.
    Парсер — `XiaomiCameraConfigParser`, тесты — `XiaomiCameraConfigParserTests`.
22. Рамки в прямом эфире нельзя обновлять только по `BirdObserved`: это событие
    срабатывает раз в cooldown (30 с) и после классификации. Для UI использовать
    `BirdWatcher.DetectionsUpdated` на каждой детекции (включая пустой список).
    Сохранение кадра/Telegram — в фоне, чтобы сеть не блокировала детекцию.
    `_saveInProgress` не даёт запускать параллельные сохранения.
23. Галерея птиц (`ISpeciesGalleryService`/`SpeciesGalleryService`) показывает
    **только** `species/crops/<folder>` — вручную размеченные кропы. Не включать
    `species/unlabeled` или автоматические кропы. Копирование: `Clipboard.SetImage`
    для вставки изображения и `Clipboard.SetFileDropList` для вложения-файла;
    обе операции в UI-потоке, с обработкой ошибок буфера обмена.
    Пагинация — страницы 20/50/100, сортировка/фильтр применяются до `Skip/Take`;
    миниатюры декодировать с сохранением пропорций (`Uniform`, DecodePixelWidth).
24. Исключённые из обучения виды хранятся в `SpeciesSettings.ExcludedFolders`
    (английские папки). `PrepareSplitAsync` обязан фильтровать их до проверки
    минимума классов; UI «Классификатор» показывает чекбоксы и не даёт обучать
    меньше 2 включённых видов. Успешное обучение обязано писать
    `species/models/history.json` и `species/runs/<run>/training.json` через
    `ISpeciesModelHistory`: дата, виды и их количество, исключения, train/val,
    параметры, метрики **лучшего чекпоинта** (`TrainingMetricsReader` читает
    `metrics.json` и `best_epoch`; не брать метрики последней эпохи).
    Установка модели отмечает версию как установленную.

## 5. Соглашения кода

- `Nullable` и `ImplicitUsings` включены; файловые namespace; primary constructors — где уместно.
- Асинхронные методы — суффикс `Async`; в Infrastructure — `ConfigureAwait(false)`.
  В UI-потоке — `Dispatcher`/`BeginInvoke`, без `.Result`/`.Wait()` (кроме завершения приложения).
- MVVM: `[ObservableProperty]`, `[RelayCommand]`; логика — в ViewModel, не в code-behind.
- Ошибки ловить на границе (UI/сервис), логировать и показывать пользователю через
  `StatusService`; не глотать исключения молча.
- Строки интерфейса — русские, сообщения логов — русские; идентификаторы — английские.
- Комментарии — только там, где неочевидно; XML-doc на публичных интерфейсах.
- Секреты (токен Telegram, passToken Xiaomi) — только в `settings.json`/`go2rtc.yaml`,
  никогда в коде, логах и git.
- Стремиться к сборке без предупреждений; не отключать анализаторы без причины.

## 6. Диагностические режимы

```powershell
BirdCam.UI.exe --smoke                              # кадр → детекция → снимок → датасет → клип
BirdCam.UI.exe --smoke --image C:\temp\bird.jpg     # детекция на картинке
BirdCam.UI.exe --ui-smoke                           # загрузка всех страниц XAML + overlay
BirdCam.UI.exe --page gallery                       # открыть страницу
BirdCam.UI.exe --screenshot settings --out C:\temp\settings.png
BirdCam.UI.exe --training-check                     # датасет + Python/ultralytics
BirdCam.UI.exe --training-check --training-smoke     # одна эпоха 320px, проверка тракта
BirdCam.UI.exe --training-check --training-ui --epochs 1 --imgsz 320 --batch 4 --workers 0
BirdCam.UI.exe --training-check --install C:\path\best.onnx
BirdCam.UI.exe --species-check
BirdCam.UI.exe --species-check --wiki "https://ru.wikipedia.org/wiki/Обыкновенная_лазоревка"
BirdCam.UI.exe --species-check --catalog-smoke "https://ru.wikipedia.org/wiki/Обыкновенная_лазоревка"
BirdCam.UI.exe --species-check --reset
BirdCam.UI.exe --species-check --species-train-smoke --epochs 3 --batch 16
BirdCam.UI.exe --species-check --classify C:\path\crop.jpg
BirdCam.UI.exe --species-check --detect-classify C:\path\frame.jpg
BirdCam.UI.exe --species-check --install C:\path\species.onnx
```

Результаты: `%LOCALAPPDATA%\BirdCam\logs\smoke.log`, `ui-smoke.log`, `training-check.log`,
`training-ui.log`, `species-check.log`, `birdcam-YYYYMMDD.log`.

`run-quiet.cmd` задаёт `OPENCV_FFMPEG_LOGLEVEL=8` и `OPENCV_FFMPEG_CAPTURE_OPTIONS=rtsp_transport;tcp`
**до** запуска процесса: OpenCV читает их при загрузке нативной библиотеки, поэтому из кода
приложения это уже поздно.

## 7. Проверка перед завершением задачи

1. `dotnet build BirdCam.slnx` — 0 ошибок (и 0 предупреждений).
2. `dotnet test BirdCam.Tests/BirdCam.Tests.csproj` — все тесты зелёные.
3. Если затронут XAML/UI — `--ui-smoke`.
4. Если затронуты захват/детекция/клипы/датасет — `--smoke` (нужны go2rtc и камера).
5. Если затронуто обучение — `--training-check`; для изменений раннера —
   `--training-check --training-ui --epochs 1 --imgsz 320 --batch 4 --workers 0`
   (полные 40 эпох в проверку не запускать).
6. Если затронут классификатор видов — `--species-check`,
   `--species-check --catalog-smoke "https://ru.wikipedia.org/wiki/…"`,
   `--species-check --species-train-smoke --epochs 3`, затем
   `--species-check --detect-classify C:\temp\frame.jpg`; для UI — `--ui-smoke`
   и `--screenshot catalog|species|classifier|birdgallery`.
7. Если менялось поведение — обновить `README.md`; для обучения детектора —
   `docs/training.md`, для видов — `docs/species.md`.
8. Не коммитить `models/`, `.tools/`, `bin/`, `obj/`, `settings.json`, `*.db`.

## 8. Частые грабли

- **Стоп → Запуск, чёрный экран.** При остановке обнулять `_bitmap`, а на тике
  перепривязывать `Frame` к новому `WriteableBitmap` (см. `LiveViewModel`).
- **ComboBox и null.** `SelectedItem` может записать `null` в строковое свойство.
  Не вызывать `.Trim()` без проверки; коллекции, привязанные к ComboBox, не очищать
  через `Clear()` — обновлять дифференциально.
- **HEVC-предупреждения** `Could not find ref with POC ...` — штатные при старте с середины GOP.
  Подавляются только переменными окружения до запуска (см. раздел 6).
- **go2rtc не запущен** — приложение должно поднять его само; проверка API и понятное
  сообщение обязательны. Внешний экземпляр не останавливать.
- **`EnsureCreated`** — схема БД создаётся один раз. При изменении модели EF нужно
  либо делать миграцию, либо явно предупредить о пересоздании `birdcam.db`.
- **Модели не в git.** После клонирования `models/` пустая — экспорт:
  `yolo export model=yolo26m.pt format=onnx opset=18 imgsz=640`.
- **Telegram** принимает видео до 50 МБ; клипы пишутся в H.264/AAC.
- **FFmpeg-путь** ищется в настройках, PATH и winget — не хардкодить.
- **Обучение на GPU AMD.** На Windows работает ROCm-сборка PyTorch из
  `.tools\rocm-venv` (`torch[device-gfx1101]`, ROCm 10.2, проверено на RX 7800 XT).
  DirectML для обучения не используется. На CPU ~40 с/эпоха, на GPU ~7–8 с/эпоха
  после MIOpen warmup. Не обещать CUDA-путь на AMD.
- **AMP на Windows/ROCm.** С включённым AMP метрики ломаются (mAP ~0.1–0.2 при
  нормальном loss). `train.py` принудительно выключает AMP для HIP; не возвращать
  `amp=True` без проверки.
- **MIOpen.** В первой эпохе возможны предупреждения `ParseAndLoadDb`/`EvaluateInvokers`
  и долгий warmup; это не ошибка обучения.
- **`trainer.loss_items`** в ultralytics 8.4 — словарь, а не тензор. В `train.py`
  усреднять значения через `mean_loss`, иначе callback падает с `'dict' object
  has no attribute 'mean'`.
- **ONNX-метаданные `names`.** Ultralytics пишет Python-dict с кириллицей;
  разбирать `YoloLabels.ParseNames`, не `JSON.parse`. В консоли Windows кириллица
  может выглядеть как `????`, проверять байты/через детектор.
- **Датасет и Colab.** `data.yaml` без `path` + `./images/...` в списках — обязательное
  условие переносимости. Абсолютные пути ломают Colab.
- **Один класс.** Автосбор пишет только `0 = bird`; «синица» — это имя класса,
  а не многоклассовая модель. Не утверждать, что модель различает другие виды.
- **Пустые labels.** Пропускаются при сплите; в датасете могут быть битые HEVC-кадры
  (серый шум) — это нормально, обучение их не берёт.
- **Классификатор видов: минимум 2 класса.** С одним классом softmax всегда 1.0;
  `SpeciesDatasetAudit.CanTrain` требует ≥2 вида и ≥10 кропов на вид. «Фон»
  не считать видом птицы.
- **EfficientNet-B2: вход 260×260.** Не менять размер без переобучения: C# и
  `train.py` используют 260, ImageNet mean/std, `Resize` (без center crop) на val.
- **ONNX classifier и external data.** `torch.onnx.export` может создать
  `best.onnx.data`; `train.py` обязан сохранить одним файлом. Иначе установка
  скопирует только `.onnx` и модель не загрузится.
- **timm/onnxscript.** Для обучения классификатора нужны `timm`, `scikit-learn`
  и `onnxscript`; `onnxruntime` — для инференса. Проверять
  `--species-check` (поле `timm`), а не только `--training-check`.
- **Детектор для видов.** С одноклассовой «синицей» другие виды не детектируются.
  Для сбора — COCO `yolo26m.onnx`, `birdClassIds=14`; классификатор — отдельно.
- **Порог вида.** При низком пороге появляются ложные виды, при высоком — «вид
  не определён». Не менять дефолт 0.6 без проверки на новых кропах.
- **Классы в metadata.** Порядок `ImageFolder` алфавитный; C# читает `names` из
  ONNX, а `labels.json` использовать для UI/установки. Не полагаться на порядок
  папок при ручном экспорте.
- **GPU и AMP.** Классификатор тоже обучается на ROCm; `use_amp=False` для
  Windows/HIP. Не включать AMP «для скорости» без проверки метрик.
- **Википедия.** API требует User-Agent; ссылка должна быть `/wiki/...`.
  `thumbnail`/`original` может не быть — форма должна сохраняться и без фото.
  Импорт только по кнопке, результат всегда в форме, не сохранять автоматически.
- **Английские папки.** `FolderName` — slug из English name, не русское название.
  Переименование папки переносит кропы и фото; при конфликте папок — ошибка,
  а не молчаливое перезаписывание.
- **`species.json`.** Это единственный источник справочника; не создавать
  параллельные списки в БД/настройках. Пустой файл `[]` — нормальное состояние.
- **`--catalog-smoke`** добавляет и удаляет тестовый вид; запускать только на
  своём профиле и проверять, что после него `species.json` снова пуст.
- **Смена IP камеры.** После перезагрузки роутера C200 может получить новый IP;
  не просить пользователя править YAML вручную. `Go2RtcManager` обязан обновить
  поток через `/api/streams`; проверка — подменить IP в `go2rtc.yaml` на заведомо
  чужой, запустить `--smoke` и убедиться, что конфиг вернулся к реальному IP.
- **Секреты go2rtc.** `/api/config` и `go2rtc.yaml` содержат Xiaomi-токен;
  читать можно, логировать нельзя. В логи и сообщения — только старый/новый IP.
- **Буфер обмена.** `Clipboard.SetImage` и `SetFileDropList` должны вызываться
  в UI-потоке и в `try/catch`: буфер может быть занят другим приложением
  (`ExternalException`/`COMException`). Не блокировать галерею на 500+ фото:
  миниатюры декодировать с `DecodePixelWidth`, а список — виртуализировать.

## 9. Git

- Коммиты — атомарные, сообщения на английском в повелительном наклонении
  (`Fix ...`, `Add ...`, `Shorten ...`).
- Push — только по явной просьбе пользователя.
- Перед коммитом проверить `git status` и не добавлять сгенерированные/локальные файлы.
- Публичный репозиторий: не коммитить скриншоты с приватным видом камеры без согласия.
