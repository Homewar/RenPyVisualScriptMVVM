# Карта проекта

## Транзакции графового редактора

| Точка входа | Ответственность |
| --- | --- |
| `Modules/GraphEditor/Views/GraphEditorView.Transactions.cs` | Связывает сохранение и Ctrl+Z / Ctrl+Y с графом, редакторами и обновлением снимка проекта. |
| `Modules/GraphEditor/Controls/GraphCanvas.History.cs` | Хранит дельты несохранённых правок холста и объединяет составные действия. |
| `Modules/GraphEditor/Services/GraphTransactionHistory.cs` | Готовит снимок сценария, проверяет ревизии и хранит обратимые дельты записанных файлов и метаданных. |
| `Modules/GraphEditor/Services/GraphRpyExporter.cs` | Планирует локальные патчи Ren’Py по снимку исходников. |
| `Modules/GraphEditor/Services/GraphViewStateStore.cs` | Читает и сериализует версионируемые метаданные в `.projectSettings/graph-view-state.json` с резервной копией. |
| `Modules/Editors/Services/ScriptFileWriter.cs` | Готовит запись файлов, повторно сверяет исходные ревизии и откатывает выполненные замены при сбое. |
| `Modules/Editors/ViewModels/ScriptEditorViewModel.cs` | Передаёт графу ревизии открытых буферов и обновляет вкладки после подтверждённой записи. |

## Отрисовка графового редактора

| Точка входа | Ответственность |
| --- | --- |
| `Modules/GraphEditor/ViewModels/GraphEditorWindowViewModel.cs` | Строит карточки Label и Python из семантического графа и находит первый фон по командам `scene`. |
| `Modules/GraphEditor/Services/StoryPortLayout.cs` | Измеряет карточки, упорядочивает выходы по исходнику и вычисляет координаты и зоны нажатия портов в мировых координатах. |
| `Modules/GraphEditor/Controls/GraphCanvas.cs`, `GraphCanvas.Presentation.cs` | Рисуют карточки, порты и слои связей с общей геометрией попадания и препятствий. |
| `Modules/GraphEditor/Services/StoryEdgeRouter.cs` | Принимает координаты портов как входные данные для существующей маршрутизации. |
| `Modules/GraphEditor/Controls/GraphCanvas.Previews.cs` | Загружает и переиспользует миниатюры через `Modules/Editors/Services/AssetThumbnailCache.cs`. |
| `Modules/GraphEditor/Controls/GraphCanvas.FileRegions.cs` | Рисует файловые секции в сохранённых границах. Фрагменты одного файла используют общий цвет. |

## Навигация графового редактора

| Точка входа | Ответственность |
| --- | --- |
| `Modules/GraphEditor/Controls/GraphCanvas.Navigation.cs` | Камера, рамка выделения, захват указателя, автопан и восстановление мирового центра. |
| `Modules/GraphEditor/Controls/GraphCanvas.Detail.cs` | Четыре уровня визуальной детализации и отсечение маршрутов по сегментам. |
| `Modules/GraphEditor/Controls/GraphMinimap.cs` | Проекция узлов, секций и viewport, перемещение камеры кликом и перетаскиванием. |
| `Modules/GraphEditor/Models/GraphViewState.cs` | Совместимое с прежними метаданными хранение камеры, сетки, мини-карты и порогов `ZoomThresholds`. |

## Геометрия графового редактора

| Точка входа | Ответственность |
| --- | --- |
| `Modules/GraphEditor/Services/StoryGeometry.cs` | Вычисляет границы содержимого, ближайшее свободное положение и минимальные цепные смещения в мировых координатах. |
| `Modules/GraphEditor/Controls/GraphCanvas.Geometry.cs` | Строит предпросмотр, применяет геометрические изменения одной операцией и инвалидирует маршруты. |
| `Modules/GraphEditor/Controls/GraphCanvas.FileRegions.cs` | Обрабатывает перемещение и resize секций, подгонку под содержимое и закрепление областей. |
| `Modules/GraphEditor/Models/GraphFileRegion.cs`, `GraphCanvas.History.cs` | Хранят границы, ручной минимум размера и закрепление в метаданных и истории холста. |

## Маршрутизация графового редактора

| Точка входа | Ответственность |
| --- | --- |
| `Modules/GraphEditor/Services/StoryEdgeRouter.cs` | Прокладывает ортогональные маршруты, учитывает препятствия, повороты, длину и пересечения, адаптирует ручные участки. |
| `Modules/GraphEditor/Services/StoryEdgeRouteCache.cs` | Переиспользует маршруты, пересчитывает связи с изменившимися портами, ручными точками или близкими препятствиями. |
| `Modules/GraphEditor/Controls/GraphCanvas.Routing.cs` | Обрабатывает выбор линий, ручное редактирование, фиксацию, сброс и отображение неизвестных целей. |
| `Modules/GraphEditor/Models/GraphViewState.cs`, `GraphCanvas.History.cs` | Хранят ручные точки и фиксацию в метаданных и Undo/Redo. |
| `Tasks/GE06-RoutingMetrics.md` | Фиксированные входные графы и измеренные метрики. |

## Глобальная компоновка

| Точка входа | Ответственность |
| --- | --- |
| `Modules/GraphEditor/Services/StoryGraphLayout.cs` | Слоистая раскладка с временным исключением обратных связей из расчёта рангов и упорядочиванием веток. |
| `Modules/GraphEditor/Services/StoryGlobalLayout.cs` | Планирует позиции и секции на копиях, проверяет закрепления и конфликты ручных маршрутов. |
| `Modules/GraphEditor/Controls/GraphCanvas.FileRegions.cs` | Применяет план одной операцией Undo/Redo и обновляет маршруты. |
| `Modules/GraphEditor/Views/GraphEditorView.axaml.cs` | Запускает начальную раскладку при отсутствии координат и запрашивает подтверждение для явной перестройки. |

## Синхронизация графа с исходником

| Точка входа | Ответственность |
| --- | --- |
| `Modules/GraphEditor/ViewModels/GraphEditorWindowViewModel.Sync.cs` | Объединяет события наблюдателя и редакторов, отменяет устаревшие запросы и проверяет ревизию перед записью. |
| `Modules/GraphEditor/Services/GraphSourceSynchronizer.cs` | Разделяет дисковые ревизии и предпросмотр буфера, сохраняет последние корректные исходники. |
| `Modules/Editors/Services/RenPyStructureReader.cs` | Переиспользует разбор неизменившихся документов и обновляет зависимости от screen. |
| `Modules/GraphEditor/Views/GraphEditorView.SourceDiff.cs`, `Modules/GraphEditor/Models/StoryGraphModel.cs` | Сопоставляют узлы, порты и переходы по подтверждённой идентичности. |
| `Modules/GraphEditor/Views/GraphEditorView.Transactions.cs` | Предоставляет `PrepareGraphSourceEditAsync` и `CommitGraphSourceEdit` поверх существующей транзакции. |

## Файловые операции и сворачивание областей

| Точка входа | Ответственность |
| --- | --- |
| `Modules/GraphEditor/Controls/GraphCanvas.Sections.cs`, `GraphCanvas.FileRegions.cs` | Рисование и контекстные команды, перенос и объединение областей одного файла через общую геометрию, сворачивание с временными портами. |
| `Modules/GraphEditor/Views/GraphEditorView.Sections.cs`, `GraphEditorView.FileMerge.cs` | Выбор файла назначения, проверка и подтверждение переноса, переименования, объединения и удаления через транзакцию графа. |
| `Modules/GraphEditor/Services/GraphRpyExporter.cs` | Проверяет исходные диапазоны, внешние ссылки и сохранность переходов при файловых операциях. |
| `Modules/GraphEditor/Services/GraphViewStateStore.cs` | Хранит свёрнутые секции по ID в `.projectSettings/graph-folded-sections.json` независимо от Undo/Redo. |
