using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.ExtensibleStorage;
using Autodesk.Revit.DB.Structure;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using FilledRegionBrush.Mosaic;
using Forms = System.Windows.Forms;

namespace FilledRegionBrush
{
    [Transaction(TransactionMode.Manual)]
    public sealed class SlabAreaCommand : IExternalCommand
    {
        const string Title = "Обновить площади в семействах";
        const string FamilyName = "263_Упрощённое армирование плиты (ОбщМод_РабПлоск)";
        const double Mm = 304.8;
        static readonly Guid SchemaId = new Guid("19a83802-af58-456c-b2c4-37a88ddb6501");
        static readonly string[] Directions = { "низ X", "низ Y", "верх X", "верх Y" };

        sealed class FloorFilter : ISelectionFilter
        {
            public bool AllowElement(Element element) { return element is Floor; }
            public bool AllowReference(Reference reference, XYZ position) { return false; }
        }

        public Result Execute(ExternalCommandData data, ref string message, ElementSet elements)
        {
            var ui = data.Application.ActiveUIDocument;
            if (ui == null) return Result.Cancelled;
            var doc = ui.Document;
            try
            {
                var selected = ui.Selection.GetElementIds().Select(doc.GetElement).ToList();
                var explicitViews = selected.OfType<ViewPlan>().ToList();
                var floors = selected.OfType<Floor>().ToList();
                var plan = explicitViews.FirstOrDefault() ?? doc.ActiveView as ViewPlan;
                if (floors.Count == 0 && plan != null)
                {
                    var visible = new FilteredElementCollector(doc, plan.Id).OfClass(typeof(Floor)).Cast<Floor>().ToList();
                    if (visible.Count == 1) floors = visible;
                }
                if (floors.Count == 0)
                    floors.Add((Floor)doc.GetElement(ui.Selection.PickObject(ObjectType.Element, new FloorFilter(), "Выберите плиту для учёта площадей")));
                var template = new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol)).OfCategory(BuiltInCategory.OST_GenericModel)
                    .Cast<FamilySymbol>().Where(t => EqualName(t.FamilyName, FamilyName)).OrderBy(t => t.Id.IntegerValue).FirstOrDefault();
                if (template == null) throw new InvalidOperationException("Загрузите семейство «" + FamilyName + "» в проект.");
                var schema = Schema.Lookup(SchemaId);
                int created = 0, updated = 0, removed = 0;
                var summary = new List<string>();
                using (var group = new TransactionGroup(doc, Title))
                {
                    group.Start();
                    foreach (var floor in floors)
                    {
                        var views = FindViews(doc, floor, explicitViews, plan);
                        var geometry = new SlabGeometry(floor);
                        if (geometry.Parts.Count > 1 && TaskDialog.Show(Title, "Плита " + floor.Id +
                            " состоит из отдельных контуров. Записать их общую площадь?", TaskDialogCommonButtons.Yes | TaskDialogCommonButtons.No)
                            != TaskDialogResult.Yes) return Result.Cancelled;
                        string prefix = floor.UniqueId + "|";
                        var instances = new FilteredElementCollector(doc).OfClass(typeof(FamilyInstance)).OfCategory(BuiltInCategory.OST_GenericModel)
                            .Cast<FamilyInstance>().Where(i => i.Symbol.Family.Id.Equals(template.Family.Id)).ToList();
                        var existing = instances.Where(i => (Tag(i,schema) ?? "").StartsWith(prefix, StringComparison.Ordinal))
                            .ToDictionary(i => Tag(i,schema).Substring(prefix.Length));
                        var areas = new SortedDictionary<string,double>();
                        var processed = new HashSet<string>();
                        foreach (var entry in views)
                        {
                            processed.Add(entry.Direction);
                            foreach (var region in new FilteredElementCollector(doc,entry.View.Id).OfClass(typeof(FilledRegion)).Cast<FilledRegion>())
                            {
                                if (region.IsMasking || region.IsHidden(entry.View)) continue;
                                int diameter = RebarAnchorage.TypeDiameter(doc.GetElement(region.GetTypeId()).Name);
                                if (diameter == 0) continue;
                                double area = geometry.IntersectionArea(region);
                                if (area <= 1e-8) continue;
                                string key = entry.Direction + "|" + diameter;
                                double previous;
                                areas.TryGetValue(key,out previous);
                                areas[key] = previous + area;
                            }
                        }
                        areas["Фон"] = RequiredValue(floor,BuiltInParameter.HOST_AREA_COMPUTED);
                        summary.Add("Плита " + floor.Id + " · " + string.Join(", ", Directions.Select(direction =>
                            direction + " — " + (processed.Contains(direction)
                                ? areas.Keys.Count(k => k.StartsWith(direction + "|", StringComparison.Ordinal)).ToString()
                                : "вид не выбран"))));
                        var adopted = new Dictionary<string,FamilyInstance>();
                        foreach (var legacy in instances.Where(i => Tag(i,schema) == null && geometry.Contains(i.Location as LocationPoint)))
                        {
                            string key = ExistingRole(legacy.Symbol);
                            if (key == null || !areas.ContainsKey(key) || existing.ContainsKey(key)) continue;
                            if (adopted.ContainsKey(key))
                                throw new InvalidOperationException("Внутри плиты " + floor.Id + " уже несколько экземпляров «" + key +
                                    "». Проверьте дубликаты перед обновлением.");
                            adopted.Add(key,legacy);
                        }
                        if (adopted.Count > 0 && TaskDialog.Show(Title, "Внутри плиты " + floor.Id + " найдены ранее размещённые экземпляры: " +
                            string.Join(", ", adopted.Select(p => p.Key + " (ID " + p.Value.Id + ")")) +
                            ". Привязать их к плите и обновить площади?", TaskDialogCommonButtons.Yes | TaskDialogCommonButtons.No)
                            != TaskDialogResult.Yes) return Result.Cancelled;
                        foreach (var pair in adopted) existing.Add(pair.Key,pair.Value);
                        var obsolete = existing.Where(p => p.Key.Contains("|") && processed.Contains(p.Key.Split('|')[0]) &&
                            !areas.ContainsKey(p.Key)).Select(p => p.Value).ToList();
                        FamilyInstance background;
                        existing.TryGetValue("Фон",out background);
                        double thickness = geometry.Thickness * Mm;
                        if (background == null && Math.Round(thickness,3) > 900 && Math.Round(thickness,3) < 1000)
                            throw new InvalidOperationException("Для плиты " + floor.Id + " толщиной " + thickness.ToString("0.#") +
                                " мм вариант лягушки не задан (между 900 и 1000 мм).");
                        var concrete = background == null ? FilledRegionGridBrushCommand.ConcreteClassForFloors(doc,new[] {floor}) : 0;
                        using (var settings = background == null ? new SlabAreaSettings(thickness,concrete) : null)
                        {
                            if (settings != null && settings.ShowDialog() != Forms.DialogResult.OK) return Result.Cancelled;
                            using (var tx = new Transaction(doc,Title))
                            {
                                tx.Start();
                                schema = schema ?? CreateSchema();
                                RenameOldTypes(doc,template,floor,prefix,schema);
                                foreach (var pair in adopted)
                                {
                                    string name = TypeName(pair.Key);
                                    var type = TypeFor(doc,pair.Value.Symbol,name,prefix + pair.Key,schema);
                                    Number(type,"Рзм.ТолщинаПлиты",geometry.Thickness,ParameterType.Length);
                                    Number(type,"Периметр плиты",RequiredValue(floor,BuiltInParameter.HOST_PERIMETER_COMPUTED),ParameterType.Length);
                                    if (!type.IsActive) type.Activate();
                                    pair.Value.Symbol = type;
                                    Mark(pair.Value,schema,prefix + pair.Key);
                                }
                                var taken = existing.Values.Except(obsolete).Select(i => i.Location as LocationPoint)
                                    .Where(p => p != null).Select(p => p.Point).ToList();
                                foreach (var key in new[] {"Фон"}.Concat(areas.Keys.Where(k => k != "Фон")))
                                {
                                    FamilyInstance instance;
                                    if (!existing.TryGetValue(key,out instance))
                                    {
                                        var parent = background == null ? template : background.Symbol;
                                        var name = TypeName(key);
                                        var symbol = TypeFor(doc,parent,name,prefix + key,schema);
                                        if (key == "Фон") ConfigureBackground(symbol,settings,geometry.Thickness,
                                            RequiredValue(floor,BuiltInParameter.HOST_PERIMETER_COMPUTED),concrete);
                                        else ConfigureExtra(symbol,background.Symbol,key);
                                        if (!symbol.IsActive) { symbol.Activate(); doc.Regenerate(); }
                                        var point = geometry.NextPoint(taken);
                                        instance = Place(doc,floor,symbol,point);
                                        taken.Add(point);
                                        Mark(instance,schema,prefix + key);
                                        if (key == "Фон") background = instance;
                                        created++;
                                    }
                                    else updated++;
                                    Number(instance,"Площадь плиты",areas[key],ParameterType.Area);
                                }
                                foreach (var item in obsolete) { doc.Delete(item.Id); removed++; }
                                if (tx.Commit() != TransactionStatus.Committed) throw new InvalidOperationException("Revit отменил запись площадей.");
                            }
                        }
                    }
                    if (group.Assimilate() != TransactionStatus.Committed) throw new InvalidOperationException("Revit отменил обновление семейств.");
                }
                TaskDialog.Show(Title,"Плит: " + floors.Count + "\nСоздано экземпляров: " + created +
                    "\nОбновлено: " + updated + "\nУдалено устаревших: " + removed +
                    "\n\nДиаметров доп. армирования по направлениям\n" + string.Join("\n",summary));
                return Result.Succeeded;
            }
            catch (Autodesk.Revit.Exceptions.OperationCanceledException) { return Result.Cancelled; }
            catch (System.OperationCanceledException) { return Result.Cancelled; }
            catch (Exception ex) { message = ex.Message; return Result.Failed; }
        }

        sealed class DirectionView
        {
            public ViewPlan View;
            public string Group, Direction;
        }

        static DirectionView ParseView(ViewPlan view)
        {
            var result = ParseViewName(view.Name);
            if (result != null) result.View = view;
            return result;
        }

        static DirectionView ParseViewName(string viewName)
        {
            var name = viewName.ToUpperInvariant();
            if (!name.Contains("ВСП")) return null;
            var match = Regex.Match(name,@"(ВЕР[ХX]|НИЗ)[^\p{L}\d]*([XYХУ])(?![\p{L}\d])");
            if (!match.Success) return null;
            string side = match.Groups[1].Value == "НИЗ" ? "низ" : "верх";
            string axis = match.Groups[2].Value.Replace('Х','X').Replace('У','Y');
            return new DirectionView {
                Direction = side + " " + axis,
                Group = Regex.Replace(name.Remove(match.Index,match.Length),@"[^\p{L}\d]","") };
        }

        static List<DirectionView> FindViews(Document doc, Floor floor, List<ViewPlan> selected, ViewPlan active)
        {
            var source = selected.Count > 0 ? selected : new FilteredElementCollector(doc)
                .OfClass(typeof(ViewPlan)).Cast<ViewPlan>().Where(v => !v.IsTemplate).ToList();
            var candidates = source.Select(ParseView).Where(v => v != null).ToList();
            if (selected.Count > 0 && candidates.Count != selected.Count)
                throw new InvalidOperationException("Выберите ВСП-виды с направлением верх/низ X/Y для одной плиты.");
            var current = active == null ? null : ParseView(active);
            if (selected.Count == 0 && current != null) candidates.RemoveAll(v => v.Group != current.Group);
            if (selected.Count == 0)
                candidates.RemoveAll(v => new FilteredElementCollector(doc,v.View.Id).OfClass(typeof(Floor))
                    .WhereElementIsNotElementType().ToElementIds().All(id => !id.Equals(floor.Id)));
            if ((selected.Count == 0 && candidates.Select(v => v.Group).Distinct().Count() > 1) ||
                candidates.GroupBy(v => v.Direction).Any(g => g.Count() > 1))
                throw new InvalidOperationException("Для плиты " + floor.Id + " найдено несколько комплектов ВСП. Выберите в диспетчере виды одной плиты и повторите команду.");
            if (candidates.Count == 0 && TaskDialog.Show(Title,"Для плиты " + floor.Id +
                " не найдены ВСП-виды. Обновить только фон?",TaskDialogCommonButtons.Yes | TaskDialogCommonButtons.No) != TaskDialogResult.Yes)
                throw new System.OperationCanceledException();
            return candidates;
        }

        static double RequiredValue(Element element, BuiltInParameter id)
        {
            var parameter = element.get_Parameter(id);
            if (parameter == null || !parameter.HasValue || parameter.AsDouble() <= 0)
                throw new InvalidOperationException("У плиты " + element.Id + " отсутствует значение " + id);
            return parameter.AsDouble();
        }

        static Schema CreateSchema()
        {
            var builder = new SchemaBuilder(SchemaId);
            builder.SetSchemaName("SlabReinforcementAreaOwner");
            builder.AddSimpleField("Key",typeof(string));
            return builder.Finish();
        }

        static string TypeName(string key)
        { return key == "Фон" ? key : "Доп_" + key.Replace("|","_Ф"); }

        static string AvailableName(string name,IEnumerable<string> occupied)
        {
            var used = new HashSet<string>(occupied,StringComparer.OrdinalIgnoreCase);
            string candidate = name;
            for (int n = 2; used.Contains(candidate); n++) candidate = "Плита " + n + " — " + name;
            return candidate;
        }

        static void RenameOldTypes(Document doc,FamilySymbol template,Floor floor,string prefix,Schema schema)
        {
            var types = template.Family.GetFamilySymbolIds().Select(id => (FamilySymbol)doc.GetElement(id)).ToList();
            foreach (var type in types)
            {
                string tag = Tag(type,schema);
                if (tag == null || !tag.StartsWith(prefix,StringComparison.Ordinal)) continue;
                string name = TypeName(tag.Substring(prefix.Length));
                string old = name + "_" + floor.Id.IntegerValue;
                if (!Regex.IsMatch(type.Name,"^" + Regex.Escape(old) + @"(?:_\d+)?$")) continue;
                type.Name = AvailableName(name,types.Where(t => !t.Id.Equals(type.Id)).Select(t => t.Name));
            }
        }

        static string ExistingRole(FamilySymbol symbol)
        {
            var enabled = Directions.Where(dir => Param(symbol,"Фон_" + dir.Replace(' ','_') + "_Вкл").AsInteger() == 1).ToList();
            if (enabled.Count == 4) return "Фон";
            if (enabled.Count != 1) return null;
            string dirName = enabled[0];
            if (!EqualName(Param(symbol,"Орг.ЗонаРасположения_Фон_" + dirName.Replace(' ','_')).AsString() ?? "", "Доп. " + dirName))
                return null;
            int diameter = (int)Math.Round(Param(symbol,"Фон_" + dirName.Split(' ')[0] + "_Диаметр").AsDouble()*Mm);
            return dirName + "|" + diameter;
        }

        static string Tag(Element e, Schema schema)
        {
            if (schema == null) return null;
            var entity = e.GetEntity(schema);
            return entity.IsValid() ? entity.Get<string>("Key") : null;
        }

        static void Mark(Element e, Schema schema, string key)
        {
            var entity = new Entity(schema);
            entity.Set("Key",key);
            e.SetEntity(entity);
        }

        static FamilySymbol TypeFor(Document doc, FamilySymbol parent, string name, string key, Schema schema)
        {
            var types = parent.Family.GetFamilySymbolIds().Select(id => (FamilySymbol)doc.GetElement(id)).ToList();
            var existing = types.FirstOrDefault(t => Tag(t,schema) == key);
            if (existing != null) return existing;
            string unique = AvailableName(name,types.Select(t => t.Name));
            var type = (FamilySymbol)parent.Duplicate(unique);
            Mark(type,schema,key);
            return type;
        }

        static FamilyInstance Place(Document doc, Floor floor, FamilySymbol type, XYZ position)
        {
            var level = (Level)doc.GetElement(floor.LevelId);
            FamilyInstance instance;
            if (type.Family.FamilyPlacementType == FamilyPlacementType.WorkPlaneBased)
                instance = doc.Create.NewFamilyInstance(level.GetPlaneReference(),
                    new XYZ(position.X,position.Y,level.ProjectElevation),XYZ.BasisX,type);
            else
                instance = doc.Create.NewFamilyInstance(position,type,level,StructuralType.NonStructural);
            doc.Regenerate();
            var point = instance.Location as LocationPoint;
            if (point == null) throw new InvalidOperationException("Семейство должно иметь точку размещения.");
            var delta = position - point.Point;
            if (delta.GetLength() > 1e-6)
            {
                var offset = instance.get_Parameter(BuiltInParameter.INSTANCE_FREE_HOST_OFFSET_PARAM);
                if (offset != null && !offset.IsReadOnly) offset.Set(offset.AsDouble() + delta.Z);
                else ElementTransformUtils.MoveElement(doc,instance.Id,delta);
                doc.Regenerate();
                if (((LocationPoint)instance.Location).Point.DistanceTo(position) > 1e-5)
                    throw new InvalidOperationException("Не удалось разместить семейство в середине толщины плиты.");
            }
            if (doc.IsWorkshared)
            {
                var workset = new FilteredWorksetCollector(doc).OfKind(WorksetKind.UserWorkset).FirstOrDefault(w => w.Name == "20_Арматура");
                var partition = instance.get_Parameter(BuiltInParameter.ELEM_PARTITION_PARAM);
                if (workset != null && partition != null && !partition.IsReadOnly) partition.Set(workset.Id.IntegerValue);
            }
            return instance;
        }

        static string Normalize(string s)
        {
            return Regex.Replace(s.ToUpperInvariant().Replace('Ё','Е').Replace('Х','X').Replace('У','Y'),@"[\s_.²]","")
                .Replace("М2","М");
        }
        static bool EqualName(string a,string b) { return Normalize(a) == Normalize(b); }

        static Parameter Param(Element e,string name)
        {
            var matches = e.Parameters.Cast<Parameter>().Where(p => EqualName(p.Definition.Name,name)).ToList();
            if (matches.Count != 1) throw new InvalidOperationException("Проверьте параметр «" + name + "» в «" + e.Name + "».");
            return matches[0];
        }

        static void Number(Element e,string name,double value,ParameterType? dimension = null)
        {
            var p = Param(e,name);
            if (dimension.HasValue && p.Definition.ParameterType != dimension.Value)
                throw new InvalidOperationException("Параметр «" + name + "» имеет тип " + p.Definition.ParameterType +
                    ". Ожидается " + dimension.Value + ".");
            SetNumber(p,name,value,e);
        }

        static void Millimeters(Element e,string name,double mm,ParameterType familyType)
        {
            var p = Param(e,name);
            var actual = p.Definition.ParameterType;
            if (actual != familyType && actual != ParameterType.Length)
                throw new InvalidOperationException("Параметр «" + name + "» имеет тип " + actual +
                    ". Ожидается " + familyType + " или Length.");
            SetNumber(p,name,actual == ParameterType.Number ? mm : mm / Mm,e);
        }

        static void SetNumber(Parameter p,string name,double value,Element e)
        {
            if (p.StorageType == StorageType.Double && Math.Abs(p.AsDouble()-value) < 1e-9) return;
            if (p.StorageType == StorageType.Integer && p.AsInteger() == value) return;
            if (p.StorageType == StorageType.String && name.Contains("Класс"))
            {
                var text = value.ToString(CultureInfo.InvariantCulture);
                if (p.AsString() == text || (!p.IsReadOnly && p.Set(text))) return;
            }
            bool ok = false;
            if (!p.IsReadOnly && p.StorageType == StorageType.Double) ok = p.Set(value);
            if (!p.IsReadOnly && p.StorageType == StorageType.Integer && value == Math.Truncate(value)) ok = p.Set((int)value);
            if (!ok) throw new InvalidOperationException("Не удалось записать «" + name + "» в «" + e.Name + "».");
        }

        static void ConfigureBackground(FamilySymbol t,SlabAreaSettings f,double thickness,double perimeter,decimal concrete)
        {
            Number(t,"Рзм.ТолщинаПлиты",thickness,ParameterType.Length);
            Number(t,"Периметр плиты",perimeter,ParameterType.Length);
            Millimeters(t,"Защитный слой сверху",(double)f.TopCover.Value,ParameterType.ReinforcementCover);
            Millimeters(t,"Защитный слой снизу",(double)f.BottomCover.Value,ParameterType.ReinforcementCover);
            Millimeters(t,"Защитный слой с торца",(double)f.SideCover.Value,ParameterType.ReinforcementCover);
            Number(t,"Арм.КлассБетона",(double)concrete);
            Number(t,"Фон_АрмКласс",500);
            foreach (var dir in Directions)
            {
                Number(t,"Фон_" + dir.Replace(' ','_') + "_Вкл",1);
                SetZoneName(t,dir,dir + " фон");
            }
            Number(t,"Фон_Верх_Диаметр",(double)f.TopDiameter.Value/Mm,ParameterType.Length);
            Number(t,"Фон_Низ_Диаметр",(double)f.BottomDiameter.Value/Mm,ParameterType.Length);
            Number(t,"Фон_Верх_Шаг",(double)f.TopPitch.Value/Mm,ParameterType.Length);
            Number(t,"Фон_Низ_Шаг",(double)f.BottomPitch.Value/Mm,ParameterType.Length);
            Number(t,"Скоба_Вкл",1);
            Number(t,"Скоба_Арм.Класс",500);
            Number(t,"Скоба_Диаметр",(double)f.Staple.Value/Mm,ParameterType.Length);
            Millimeters(t,"Скоба_Шаг",(double)Math.Min(f.TopPitch.Value,f.BottomPitch.Value),ParameterType.Number);
            Number(t,"Скоба_Длина",RebarAnchorage.StapleLength(concrete,(int)f.Staple.Value)/Mm,ParameterType.Length);
            double mm = Math.Round(thickness * Mm,4);
            Number(t,"Лягушка_Вкл",mm >= 1000 ? 0 : 1);
            if (mm < 1000)
            {
                Number(t,"Лягушка_Диаметр",(mm <= 250 ? 10 : 16)/Mm,ParameterType.Length);
                Number(t,"Лягушка_АрмКласс",mm <= 250 ? 240 : 500);
                Number(t,"Лягушка_Колво на м²",(double)f.ChairCount.Value);
            }
        }

        static void SetZoneName(FamilySymbol t,string direction,string value)
        {
            var p = Param(t,"Орг.ЗонаРасположения_Фон_" + direction.Replace(' ','_'));
            if (p.AsString() != value && (p.IsReadOnly || !p.Set(value)))
                throw new InvalidOperationException("Не удалось записать «" + p.Definition.Name + "».");
        }

        static void ConfigureExtra(FamilySymbol t,FamilySymbol background,string key)
        {
            string[] parts = key.Split('|');
            foreach (var dir in Directions)
            {
                Number(t,"Фон_" + dir.Replace(' ','_') + "_Вкл",dir == parts[0] ? 1 : 0);
                if (dir == parts[0]) SetZoneName(t,dir,"Доп. " + dir);
            }
            string side = parts[0].Split(' ')[0];
            Number(t,"Фон_" + side + "_Диаметр",int.Parse(parts[1],CultureInfo.InvariantCulture)/Mm,ParameterType.Length);
            string pitch = "Фон_" + side + "_Шаг";
            Number(t,pitch,Param(background,pitch).AsDouble(),ParameterType.Length);
            Number(t,"Скоба_Вкл",0);
            Number(t,"Лягушка_Вкл",0);
        }
    }
}
