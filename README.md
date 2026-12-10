# ReinForcementTools

Комплект для Revit 2019 и 2021. На вкладке **«Рисование штриховки»** доступны кисть штриховки, контекстный фильтр и **«Среднее по линии»** для DXF мозаик ЛИРА-САПР.

Сборка общего установочного архива из корня репозитория:

```powershell
.\FilledRegionBrush\Build-Package.ps1 -RevitVersion 2021
```

Для Revit 2019 укажите `-RevitVersion 2019`. Распакуйте архив из `FilledRegionBrush/dist`, закройте Revit и запустите `Install.cmd`. Подробности в [описании комплекта](FilledRegionBrush/README.md).

[MosaicValuePicker](MosaicValuePicker/README.md) содержит самостоятельную версию с запросом значения по точке и средним по линии. [dxf-mosaic](dxf-mosaic/README.md) содержит анализатор структуры экспорта.
