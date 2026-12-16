# Карта проекта

## Транзакции графового редактора

| Точка входа | Ответственность |
| --- | --- |
| `Modules/GraphEditor/Views/GraphEditorView.Transactions.cs` | Связывает сохранение и Ctrl+Z / Ctrl+Y с графом, редакторами и обновлением снимка проекта. |
| `Modules/GraphEditor/Views/GraphEditorView.History.cs` | Показывает единую ленту черновых и сохранённых действий и вызывает переход к выбранному состоянию. |
| `Modules/GraphEditor/Controls/GraphCanvas.History.cs` | Хранит именованные дельты несохранённых правок и готовит целевое состояние холста перед применением. |
| `Modules/GraphEditor/Services/GraphTransactionHistory.cs` | Хранит именованные дельты файлов и метаданных. Проверяет промежуточные ревизии и записывает итог перехода через существующую транзакцию. |
| `Modules/GraphEditor/Services/GraphRpyExporter.cs` | Планирует локальные патчи Ren’Py по снимку исходников. |
| `Modules/GraphEditor/Services/GraphViewStateStore.cs` | Читает и сериализует версионируемые метаданные в `.projectSettings/graph-view-state.json` с резервной копией. |
| `Modules/Editors/Services/ScriptFileWriter.cs` | Готовит запись файлов, повторно сверяет исходные ревизии и откатывает выполненные замены при сбое. |
| `Modules/Editors/ViewModels/ScriptEditorViewModel.cs` | Передаёт графу ревизии открытых буферов и обновляет вкладки после подтверждённой записи. |

## Отрисовка графового редактора

| Точка входа | Ответственность |
| --- | --- |
| `Modules/GraphEditor/Models/StoryGraphModel.cs`, `Modules/GraphEditor/ViewModels/GraphEditorWindowViewModel.cs` | Создают карточки Python для фрагментов с распознанными `renpy.jump()` и `renpy.call()` внутри сцены и находят первый фон по командам `scene`. |
| `Modules/GraphEditor/Services/StoryPortLayout.cs` | Измеряет карточки, упорядочивает выходы по исходнику и вычисляет координаты и зоны нажатия портов в мировых координатах. |
| `Modules/GraphEditor/Controls/GraphCanvas.cs`, `GraphCanvas.Presentation.cs` | Рисуют карточки, порты и слои связей с общей геометрией попадания и препятствий. |
| `Modules/GraphEditor/Services/StoryEdgeRouter.cs` | Принимает координаты портов как входные данные для существующей маршрутизации. |
| `Modules/GraphEditor/Controls/GraphCanvas.Previews.cs` | Загружает и переиспользует миниатюры через `Modules/Editors/Services/AssetThumbnailCache.cs`. |
| `Modules/GraphEditor/Views/GraphEditorView.Information.cs` | Управляет предпросмотром по наведению, списком меток, диагностикой, счётчиками и статической достижимостью на правой панели. |
| `Modules/GraphEditor/Controls/GraphCanvas.Information.cs` | Предоставляет видимые счётчики, поиск карточки под указателем, раскрытие секций и предупреждения для их заголовков. |
| `Modules/GraphEditor/Controls/GraphCanvas.FileRegions.cs` | Рисует файловые секции в сохранённых границах. Фрагменты одного файла используют общий цвет. |

## Навигация графового редактора

Общий сценарий и замеры 50/200/1000 узлов реализованы в `Tests/GraphAuditTests.cs`. Результаты и снимок окна приведены в [аудите GE-16](Tasks/GE16-Audit.md).

| Точка входа | Ответственность |
| --- | --- |
| `Modules/GraphEditor/Controls/GraphCanvas.Navigation.cs` | Камера, рамка выделения, захват указателя, автопан и восстановление мирового центра. |
| `Modules/GraphEditor/Controls/GraphCanvas.Detail.cs` | Четыре уровня визуальной детализации и отсечение маршрутов по сегментам. |
| `Modules/GraphEditor/Controls/GraphMinimap.cs` | Проекция узлов, секций и viewport, перемещение камеры кликом и перетаскиванием. |
| `Modules/GraphEditor/Models/GraphViewState.cs` | Совместимое с прежними метаданными хранение камеры, сетки, мини-карты и порогов `ZoomThresholds`. |

## Геометрия графового редактора

| Точка входа | Ответственность |
| --- | --- |
| `Modules/GraphEditor/Services/StoryGeometry.cs` | Вычисляет границы содержимого, ищет свободное место внутри заданной области и рассчитывает цепные смещения в мировых координатах. |
| `Modules/GraphEditor/Controls/GraphCanvas.Geometry.cs` | Показывает контур узла между областями без растягивания исходной рамки, применяет геометрический план одной операцией и инвалидирует маршруты. |
| `Modules/GraphEditor/Controls/GraphCanvas.FileRegions.cs` | Обрабатывает перемещение секций, изменение размера за четыре угла, подгонку под содержимое и закрепление областей. |
| `Modules/GraphEditor/Models/GraphFileRegion.cs`, `GraphCanvas.History.cs` | Хранят границы, ручной минимум размера и закрепление в метаданных и истории холста. |
| `Modules/GraphEditor/Controls/GraphCanvas.Alignment.cs` | Выравнивание, распределение и направляющие с расстояниями через общую геометрию холста. |

## Маршрутизация графового редактора

| Точка входа | Ответственность |
| --- | --- |
| `Modules/GraphEditor/Services/StoryEdgeRouter.cs` | Прокладывает ортогональные маршруты, обходит препятствия и убирает возвраты по всей ручной линии, включая отрезки у портов. |
| `Modules/GraphEditor/Services/StoryEdgeRouteCache.cs` | Переиспользует маршруты, пересчитывает связи с изменившимися портами, ручными точками или близкими препятствиями. |
| `Modules/GraphEditor/Controls/GraphCanvas.Routing.cs` | Расставляет ручки вдоль фактической линии с зазором между ними и у портов, рисует отдельный предпросмотр перетаскивания. |
| `Modules/GraphEditor/Controls/GraphCanvas.cs` | Открывает контекстные меню по завершённому жесту и закрывает их при клике вне меню или по Escape. |
| `Modules/GraphEditor/Models/GraphViewState.cs`, `GraphCanvas.History.cs` | Хранят ручные точки и фиксацию в метаданных и Undo/Redo. |
| `Tasks/GE06-RoutingMetrics.md` | Фиксированные входные графы и измеренные метрики. |

## Глобальная компоновка

| Точка входа | Ответственность |
| --- | --- |
| `Modules/GraphEditor/Services/StoryGraphLayout.cs` | Слоистая раскладка с исключением обратных связей из расчёта рангов. Учитывает порядок портов и переставляет свободные соседние карточки и файловые группы, если уменьшается число пересечений. При равном числе предпочитает варианты с меньшим числом пересечений веток выбора. |
| `Modules/GraphEditor/Services/StoryGlobalLayout.cs` | Планирует позиции и секции на копиях, проверяет закрепления и конфликты ручных маршрутов. |
| `Modules/GraphEditor/Controls/GraphCanvas.FileRegions.cs` | Применяет план одной операцией Undo/Redo и обновляет маршруты. |
| `Modules/GraphEditor/Views/GraphEditorView.axaml.cs` | Запускает начальную раскладку при отсутствии координат и запрашивает подтверждение для явной перестройки. |

## Синхронизация графа с исходником

| Точка входа | Ответственность |
| --- | --- |
| `Modules/GraphEditor/ViewModels/GraphEditorWindowViewModel.Sync.cs` | Объединяет события наблюдателя и редакторов, отменяет устаревшие запросы и проверяет ревизию перед записью. |
| `Modules/GraphEditor/Services/GraphSourceSynchronizer.cs` | Разделяет дисковые ревизии и предпросмотр буфера. При ошибке сохраняет последний корректный снимок файла или показывает распознанную часть дисковой версии. |
| `Modules/Editors/Services/ScriptDocument.cs`, `RenPyStructureReader.cs` | Разбирают метки, локальные имена и переходы, включая многострочные вызовы Python, и переиспользуют разбор неизменившихся документов. |
| `Modules/GraphEditor/Views/GraphEditorView.SourceDiff.cs`, `Modules/GraphEditor/Models/StoryGraphModel.cs` | Сопоставляют узлы, порты и переходы по подтверждённой идентичности. |
| `Modules/GraphEditor/Views/GraphEditorView.Transactions.cs` | Предоставляет `PrepareGraphSourceEditAsync` и `CommitGraphSourceEdit` поверх существующей транзакции. |

## Файловые операции и сворачивание областей

| Точка входа | Ответственность |
| --- | --- |
| `Modules/GraphEditor/Controls/GraphCanvas.Sections.cs`, `GraphCanvas.FileRegions.cs` | Рисование и контекстные команды, перенос узлов перетаскиванием с предпросмотром размещения и расширения области, сворачивание с временными портами. |
| `Modules/GraphEditor/Views/GraphEditorView.Sections.cs`, `GraphEditorView.FileMerge.cs` | Выбор файла назначения, проверка и подтверждение переноса, переименования, объединения и удаления через транзакцию графа. |
| `Modules/GraphEditor/Services/GraphRpyExporter.cs` | Проверяет исходные диапазоны, внешние ссылки и сохранность переходов при файловых операциях. |
| `Modules/GraphEditor/Services/GraphViewStateStore.cs` | Хранит свёрнутые секции по ID в `.projectSettings/graph-folded-sections.json` независимо от Undo/Redo. |

## Редактирование узлов и переходов

| Точка входа | Ответственность |
| --- | --- |
| `Modules/GraphEditor/Controls/GraphCanvas.NodeEdits.cs` | Ведёт жест соединения от конкретного порта, передаёт команды создания и удаления, выделяет созданную карточку. |
| `Modules/GraphEditor/Views/GraphEditorView.NodeEdits.cs` | Выбирает файл и цель, планирует локальное размещение, сохраняет исходник и метаданные одной транзакцией. |
| `Modules/GraphEditor/Services/GraphRpyExporter.NodeEdits.cs` | Составляет точечные правки и сверяет переходы в проекции. Проверяет безопасное удаление и переподключение. |
| `Modules/Editors/Services/ScriptDocument.cs`, `RenPyStructureReader.cs` | Распознают отметки явных Python-карточек и отсоединённых пустых веток. |

## Буфер графа

| Точка входа | Ответственность |
| --- | --- |
| `Modules/GraphEditor/Models/GraphClipboard.cs` | Версионируемый снимок с кодом, внутренними переходами, относительными координатами и данными области. |
| `Modules/GraphEditor/Views/GraphEditorView.Clipboard.cs` | Команды Ctrl+C/X/V/D, буфер обмена, выбор файла и транзакция вставки. Перед вырезанием проверяет пригодность снимка. |
| `Modules/GraphEditor/Controls/GraphCanvas.Clipboard.cs` | Привязка вставки к курсору, сохранение взаимного расположения карточек и размещение целого фрагмента области. |
| `Modules/GraphEditor/Services/GraphRpyExporter.Clipboard.cs` | Выделяет целые блоки, создаёт уникальные имена, переписывает внутренние и отсоединяет внешние статические переходы. Проверяет результат на проекции сценария. |

## Заметки и логические группы

| Точка входа | Ответственность |
| --- | --- |
| `Modules/GraphEditor/Models/GraphNote.cs` | Хранит оформление, членство группы, привязку комментария и запасную позицию. |
| `Modules/GraphEditor/Controls/GraphCanvas.Planning.cs` | Рисует вспомогательные элементы, разрешает привязки и планирует перемещение логической группы через общую геометрию. |
