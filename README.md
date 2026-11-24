# BirdCam

Приложение для наблюдения за птицами у кормушки через камеру Xiaomi C200:
живое видео, снимки и клипы, детекция птиц (YOLO/ONNX), накопление датасета
и отправка фото в Telegram.

![Прямой эфир](docs/live.png)

## Возможности

- Прямой эфир с RTSP-потока go2rtc (HEVC 1080p) и рамки детекций поверх видео.
- Снимки в JPEG и клипы в MP4 (H.264/AAC) через ffmpeg.
- Автодетекция YOLO26m ONNX: DirectML (AMD/NVIDIA/Intel) или CPU.
- Классификатор вида EfficientNet-B2: справочник с импортом из Википедии,
  разметка кропов, обучение на GPU, подпись вида в эфире и Telegram.
- Справочник видов: русское и английское названия, фото, описание, английская
  папка; английские имена классов стабильны в ONNX.
- Датасет: кадры, YOLO-разметка и кропы птиц; статистика и экспорт в ZIP.
- Обучение YOLO-детектора: вкладка «Обучение YOLO» готовит train/val, запускает
  ultralytics и устанавливает `best.onnx`; CPU, GPU AMD (ROCm) или Colab.
- Галерея: просмотр, открытие файла/папки, удаление, отправка в Telegram.
- SQLite: история файлов, детекций и примеров датасета.

Стек: .NET 10 WPF (MVVM), EF Core/SQLite, OpenCV, ONNX Runtime, ffmpeg, Telegram.Bot.
Слои: `BirdCam.Domain` → `BirdCam.Application` → `BirdCam.Infrastructure` → `BirdCam.UI`.

## Требования

- Windows 10/11 и .NET 10 SDK.
- [go2rtc](https://github.com/AlexxIT/go2rtc) с потоком камеры
  (по умолчанию `rtsp://127.0.0.1:8554/c200`; для C200 HD нужен `subtype=3`).
  BirdCam запускает его вместе с приложением и останавливает при выходе;
  путь к `go2rtc.exe` можно указать в настройках, пустой — автопоиск в PATH и типовых папках.
- ffmpeg (winget-версия находится автоматически, путь можно задать в настройках).
- ONNX-модель в `models/` — в репозиторий веса не коммитятся.
- Для обучения: Python 3.12/3.13 с ultralytics; на RX 7800 XT работает
  GPU-обучение через ROCm 10.2 (`torch[device-gfx1101]`). Для видов нужны
  `timm`, `scikit-learn`, `onnxscript`. Подробности —
  [docs/training.md](docs/training.md) и [docs/species.md](docs/species.md).

## Запуск

```powershell
dotnet build BirdCam.slnx
dotnet run --project BirdCam.UI
```

`run-quiet.cmd` запускает приложение без предупреждений HEVC-декодера в консоли.

Экспорт модели (нужен Python 3.12/3.13):

```powershell
py -3.13 -m venv .tools\venv
.\.tools\venv\Scripts\python.exe -m pip install ultralytics onnx onnxslim timm scikit-learn onnxscript
cd models
..\.tools\venv\Scripts\python.exe -c "from ultralytics import YOLO; YOLO('yolo26m.pt').export(format='onnx', opset=18, imgsz=640)"
```

Доступны `yolo26n`, `yolo26s`, `yolo26m` (по умолчанию m) и `yolo11n`;
модель переключается в настройках.

## Настройка

Во вкладке «Настройки» задаются RTSP-адрес, модель, порог и интервал детекции,
путь к ffmpeg, путь и API go2rtc, токен и chat id Telegram. Доступность go2rtc
проверяется при старте и каждые 5 секунд; статус виден в панели «Поток».
Автодетекция включена по умолчанию: найденные птицы сохраняются в датасет
и (опционально) отправляются в Telegram. Рамки в эфире обновляются по каждому
циклу детекции; сохранение и Telegram работают в фоне и не подвешивают рамки.

Telegram: создайте бота у [@BotFather](https://t.me/BotFather), узнайте `chat_id`
через `getUpdates`, вставьте оба значения в настройках и нажмите тест.

### Если камера сменила IP

После перезагрузки роутера Xiaomi C200 может получить другой адрес. BirdCam при
старте и раз в минуту сверяет IP из `go2rtc.yaml` с облачным списком Xiaomi
(через `/api/xiaomi`) и сам обновляет поток через `/api/streams`, без перезапуска
и ручной правки. В логе появляется строка `IP камеры изменился: ... -> ...`.

Если камера не находится в облаке или провайдер блокирует запрос, закрепите IP
за MAC камеры в DHCP-резервации роутера.

## Данные

```
%LOCALAPPDATA%\BirdCam\
├── birdcam.db                  SQLite
├── settings.json               настройки (в т.ч. токен бота)
├── logs\                       логи
├── media\                      snapshots, clips, thumbs
├── models\                     ONNX-модели
├── training\                   train.py, runs, logs
├── species\                    species.json, images, crops, train/val, runs
└── dataset\                    data.yaml, train/val.txt, images, labels, crops
```

## Обучение YOLO-детектора

Вкладка **«Обучение YOLO»** — это обучение только детектора, который отвечает
«где птица», а не «какой вид». Проверка датасета → «Подготовить сплит» → параметры →
«Начать обучение» → «Установить и использовать». Приложение само готовит
`train.txt`/`val.txt` и `data.yaml`, запускает ultralytics в отдельном процессе
и переключает детектор на новый `best.onnx` (класс птицы = `0`).

Подробный гайд, ручные команды и обучение в Colab — в [docs/training.md](docs/training.md).
Датасет совместим с ultralytics: `data.yaml` содержит относительные списки
`train.txt`/`val.txt`, поэтому папку можно распаковать где угодно.

![Обучение](docs/training.png)

## Справочник и классификатор видов

Вкладка **«Справочник»** — добавить вид по ссылке на Википедию: приложение
подтянет русское и английское названия, фото и описание, вы проверите и сохраните.
Английское название становится именем папки (`eurasian_blue_tit`), русское
остаётся подписью.

Вкладка **«Разметка»** — разложить кропы по видам. Нужно минимум **2 вида** и
по 10 кропов; для качества — 100+ на вид. Кнопка «Сбросить разметку» возвращает
все кропы в очередь.

Вкладка **«Классификатор»** — обучение EfficientNet-B2, установка ONNX и порог
вида. Пока классификатор выключен, приложение работает как раньше: детектор и
подпись «птица».

Для сбора других видов детектор должен быть `yolo26m.onnx` с классом `14`
(COCO bird); одноклассовая модель «синица» увидит только синиц.

Подробно: [docs/species.md](docs/species.md).

![Справочник](docs/catalog.png)
![Разметка](docs/species.png)

## Диагностика

```powershell
BirdCam.UI.exe --smoke                                  # кадр → детекция → снимок → датасет → клип
BirdCam.UI.exe --smoke --image C:\temp\bird.jpg         # детекция на картинке
BirdCam.UI.exe --ui-smoke                               # проверка загрузки страниц XAML
BirdCam.UI.exe --page gallery                           # открыть нужную страницу
BirdCam.UI.exe --training-check                         # датасет + Python/ultralytics
BirdCam.UI.exe --training-check --training-smoke         # одна эпоха 320px
BirdCam.UI.exe --species-check                          # справочник + кропы + timm/GPU
BirdCam.UI.exe --species-check --wiki "https://ru.wikipedia.org/wiki/Обыкновенная_лазоревка"
BirdCam.UI.exe --species-check --catalog-smoke "https://ru.wikipedia.org/wiki/Обыкновенная_лазоревка"
BirdCam.UI.exe --species-check --reset                  # сбросить разметку
BirdCam.UI.exe --species-check --species-train-smoke --epochs 3
```

Результаты пишутся в `%LOCALAPPDATA%\BirdCam\logs`.

## Примечания

- Сообщения `[hevc] Could not find ref with POC ...` — штатные предупреждения декодера
  при подключении с середины GOP; на видео не влияют. Подавляются `run-quiet.cmd`
  или переменными `OPENCV_FFMPEG_LOGLEVEL=8` и `OPENCV_FFMPEG_CAPTURE_OPTIONS=rtsp_transport;tcp`
  **до** запуска процесса.
- Одна камера и один поток. COCO-модель различает класс «bird», но не вид —
  виды определяет только классификатор EfficientNet-B2 по кропу.
- При переключении на COCO-модель верните «Классы птиц» = `14`; у своей
  YOLO-модели — `0`.
- Классификатор вида — отдельная ONNX-модель; при уверенности ниже порога
  ставится «вид не определён». Новый вид требует своих кропов и переобучения
  классификатора.
- Вкладка «Обучение YOLO» не нужна для определения видов: она дообучает только
  детектор. Для видов используйте «Справочник» → «Разметка» → «Классификатор».
- Обучение: CPU ~42 с/эпоха при 640px и 328 кадрах; на RX 7800 XT через
  ROCm 10.2 — ~7–8 с/эпоха после первой (MIOpen warmup). DirectML для обучения
  не используется; GPU-сборка PyTorch ставится из индекса AMD (см. гайд).
- Если go2rtc уже запущен вручную, приложение использует его и не закрывает при выходе.
  Останавливается только экземпляр, запущенный самим BirdCam.
- Токен Xiaomi в go2rtc периодически истекает; Telegram принимает видео до 50 МБ.
- Не открывайте порты go2rtc (1984/8554/8555) в интернет: веб-интерфейс без пароля,
  а `settings.json` содержит токен бота.
