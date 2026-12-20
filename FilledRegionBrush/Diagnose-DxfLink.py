# -*- coding: utf-8 -*-
"""RevitPythonShell. Run on the plan where Brush fails to find the DXF."""
import clr

clr.AddReference("RevitAPI")

from Autodesk.Revit import DB
from System import AppDomain, Array, BitConverter, Environment, Object
from System.Globalization import CultureInfo
from System.IO import File, FileAccess, FileMode, FileShare, Path
from System.Reflection import BindingFlags
from System.Security.Cryptography import SHA256
from System.Text import Encoding


def id_value(element_id):
    return element_id.Value if hasattr(element_id, "Value") else element_id.IntegerValue


def element_name(element):
    if element is None:
        return u""
    try:
        return element.Name or u""
    except AttributeError:
        # Some Revit versions expose ElementType.Name as a setter in IronPython.
        return DB.Element.Name.GetValue(element) or u""


def message(error):
    while getattr(error, "InnerException", None) is not None:
        error = error.InnerException
    return getattr(error, "Message", None) or str(error)


def is_dxf(path):
    return bool(path and path.lower().endswith(".dxf"))


def same_text(first, second):
    return first is not None and second is not None and first.lower() == second.lower()


def collect(doc, element_class, view=None):
    collector = (DB.FilteredElementCollector(doc) if view is None
                 else DB.FilteredElementCollector(doc, view.Id))
    try:
        return list(collector.OfClass(element_class).ToElements())
    finally:
        collector.Dispose()


def display_path(model_path):
    if model_path is None:
        return None
    try:
        return DB.ModelPathUtils.ConvertModelPathToUserVisiblePath(model_path)
    finally:
        model_path.Dispose()


def cad_type_info(element_type):
    info = {
        "name": element_name(element_type), "external": False,
        "saved": None, "absolute": None, "status": None, "error": None
    }
    if element_type is None:
        return info
    errors = []
    try:
        info["external"] = element_type.IsExternalFileReference()
        if info["external"]:
            reference = element_type.GetExternalFileReference()
            if reference is not None:
                try:
                    # This is the path used by MosaicSource.LinkedPath().
                    reads = (
                        ("absolute", lambda: display_path(reference.GetAbsolutePath())),
                        ("saved", lambda: display_path(reference.GetPath())),
                        ("status", reference.GetLinkedFileStatus)
                    )
                    for name, read in reads:
                        try:
                            info[name] = read()
                        except Exception as error:
                            errors.append(u"{0} · {1}".format(name, message(error)))
                finally:
                    reference.Dispose()
    except Exception as error:
        errors.append(message(error))
    info["error"] = u" | ".join(errors)
    return info


def disk_binding(doc, view):
    if not doc.PathName:
        return None, None
    key = CultureInfo.InvariantCulture.TextInfo.ToUpper(doc.PathName) + "|" + view.UniqueId
    sha = SHA256.Create()
    try:
        digest = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(key)))
    finally:
        sha.Dispose()
    folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                          "FilledRegionGridBrush", "MosaicSources")
    config = Path.Combine(folder, digest.replace("-", "") + ".txt")
    if not File.Exists(config):
        return None, config
    lines = File.ReadAllLines(config)
    if len(lines) != 3 or not lines[0] or not is_dxf(lines[2]):
        print(u"Формат файла привязки не распознан · {0}".format(config))
        return None, config
    return (lines[0], lines[1], lines[2]), config


def session_binding(assembly, doc, view):
    if assembly is None:
        return None
    source_type = assembly.GetType("FilledRegionBrush.Mosaic.MosaicSource")
    if source_type is None:
        return None
    cache = source_type.GetField("SessionChoices", BindingFlags.NonPublic | BindingFlags.Static)
    if cache is None:
        return None
    # Inspect the current choice without populating or changing Brush's cache.
    found, choices = cache.GetValue(None).TryGetValue(doc)
    if found and choices.ContainsKey(view.UniqueId):
        entry = choices[view.UniqueId]
        return entry.ImportId, entry.Identity, entry.Path
    return None


def cad_instance_info(instance, view, type_info, view_ids, selected_ids):
    number = id_value(instance.Id)
    owner = id_value(instance.OwnerViewId)
    different_view = instance.ViewSpecific and owner not in (id_value(view.Id), id_value(view.GetPrimaryViewId()))
    hidden = instance.IsHidden(view) or (view.IsTemporaryHideIsolateActive() and
        not view.IsElementVisibleInTemporaryViewMode(DB.TemporaryViewMode.TemporaryHideIsolate, instance.Id))
    category = instance.Category
    category_hidden = view.AreImportCategoriesHidden or (category is not None and view.GetCategoryHidden(category.Id))
    link_path = type_info["absolute"] if instance.IsLinked else None
    identity = link_path if link_path is not None else type_info["name"]
    return {
        "id": number, "unique_id": instance.UniqueId, "owner": owner,
        "name": type_info["name"], "type_id": id_value(instance.GetTypeId()),
        "linked": instance.IsLinked, "link_path": link_path, "identity": identity,
        "in_view": number in view_ids, "selected": number in selected_ids,
        "category_id": None if category is None else id_value(category.Id),
        "category_name": category.Name if category is not None else u"",
        "different_view": different_view, "hidden": hidden, "category_hidden": category_hidden,
        "eligible": not (different_view or hidden or category_hidden)
    }


def cad_layers(view, category):
    return [(layer.Name, view.GetCategoryHidden(layer.Id)) for layer in category.SubCategories]


def choose_instance(records, binding):
    # Same order as FilledRegionBrush.Mosaic.MosaicSource.FindImport().
    eligible = [item for item in records if item["eligible"]]
    placed = [item for item in eligible if item["in_view"]]
    dxf = [item for item in placed if is_dxf(item["identity"]) or is_dxf(item["name"])
           or is_dxf(item["category_name"])]
    links = [item for item in dxf if item["linked"]]
    if links:
        dxf = links
    if len(dxf) == 1:
        return dxf[0], u"единственный DXF на активном виде", dxf
    if len(placed) == 1 and not Path.HasExtension(placed[0]["name"]):
        return placed[0], u"единственный CAD на виде с именем без расширения", dxf
    selected = [item for item in dxf if item["selected"]]
    if len(selected) == 1:
        return selected[0], u"единственный допустимый CAD в выделении", dxf
    if binding is not None:
        for item in dxf:
            if item["unique_id"] == binding[0]:
                return item, u"сохранённая привязка этого вида", dxf
    if len(dxf) > 1:
        return None, u"несколько экземпляров DXF на виде, нужен выбор", dxf
    return None, u"автоматический выбор не нашёл подходящую подложку", dxf


def choose_path(item, binding):
    # This models automatic resolution without a newly supplied file path.
    if (not item["linked"] and binding is not None and item["unique_id"] == binding[0]
            and same_text(item["identity"], binding[1]) and File.Exists(binding[2])):
        return binding[2], u"из сохранённой привязки"
    path = item["link_path"]
    if is_dxf(path) and File.Exists(path):
        return path, u"из связи САПР"
    return None, None


def probe_dxf(assembly, path):
    # Use the already loaded Brush parser when this build exposes it.
    print(u"Проверка файла · {0}".format(path))
    try:
        stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)
        try:
            print(u"Файл читается · {0} байт".format(stream.Length))
        finally:
            stream.Dispose()
        if assembly is None:
            return
        index_type = assembly.GetType("FilledRegionBrush.Mosaic.MosaicIndex")
        load = index_type.GetMethod("LoadForFill") if index_type is not None else None
        if load is None:
            return
        index = load.Invoke(None, Array[Object]([path]))
        faces = index_type.GetField("Faces").GetValue(index)
        values = index_type.GetProperty("ValueCount").GetValue(index, None)
        matched = index_type.GetProperty("MatchedValueCount").GetValue(index, None)
        ambiguous = index_type.GetProperty("Ambiguous").GetValue(index, None)
        palette = index_type.GetProperty("Palette").GetValue(index, None)
        bands = palette.GetType().GetProperty("Bands").GetValue(palette, None)
        band_count = len(list(bands))
        print(u"ЛИРА · 3DFACE {0} · подписей {1} · сопоставлено {2} · неоднозначно {3} · диапазонов DXF {4}".format(
            faces.Count, values, matched, ambiguous, band_count))
        if matched == 0 or ambiguous != 0:
            print(u"Brush отклонит файл при сопоставлении подписей с ячейками.")
        elif band_count < 2:
            print(u"Для заполнения понадобится шкала .shk или палитра в layer_result_palette.")
    except Exception as error:
        print(u"Ошибка чтения DXF · {0}".format(message(error)))


def diagnose(ui_doc):
    doc = ui_doc.Document
    view = doc.ActiveView
    print(u"Revit {0} · {1}".format(doc.Application.VersionNumber, doc.Title))
    print(u"Активный вид · {0} · {1} · ID {2}".format(
        element_name(view), view.ViewType, id_value(view.Id)))
    is_plan = isinstance(view, DB.ViewPlan) and not view.IsTemplate
    if not is_plan:
        print(u"Brush запускается на обычном плане. Сейчас открыт другой тип вида.")
    primary = id_value(view.GetPrimaryViewId())
    if primary >= 0:
        print(u"Основной вид зависимого плана · ID {0}".format(primary))
    if view.IsTemporaryHideIsolateActive():
        print(u"На виде включено временное скрытие или изоляция.")
    if getattr(view, "AreImportCategoriesHidden", False):
        print(u"На виде выключен общий показ импортированных категорий.")

    assemblies = [item for item in AppDomain.CurrentDomain.GetAssemblies()
                  if item.GetName().Name == "FilledRegionBrush"]
    for assembly in assemblies:
        print(u"Загруженная DLL Brush · {0}".format(assembly.Location))
    brush = assemblies[0] if len(assemblies) == 1 else None
    if len(assemblies) > 1:
        print(u"Загружено несколько DLL Brush. Сверьте их пути с манифестом Revit.")
    if brush is not None:
        source_type = brush.GetType("FilledRegionBrush.Mosaic.MosaicSource")
        if source_type is not None and source_type.GetMethod("KnownOnView") is None:
            print(u"У загруженной сборки другой механизм выбора DXF. Итог ниже по текущему исходнику Brush.")

    binding = None
    try:
        binding = session_binding(brush, doc, view)
    except Exception as error:
        print(u"Привязка сеанса недоступна · {0}".format(message(error)))
    binding_source = u"сеанс Revit"
    if binding is None:
        try:
            binding, binding_source = disk_binding(doc, view)
        except Exception as error:
            print(u"Ошибка чтения файла привязки · {0}".format(message(error)))
    if binding is not None:
        print(u"Сохранённая привязка · {0} · {1}".format(binding_source, binding[2]))
    else:
        print(u"Сохранённая привязка для этого вида отсутствует.")

    types = {id_value(item.Id): cad_type_info(item) for item in collect(doc, DB.CADLinkType)}
    view_ids = set()
    if DB.FilteredElementCollector.IsViewValidForElementIteration(doc, view.Id):
        view_ids = {id_value(item.Id) for item in collect(doc, DB.ImportInstance, view)}
    selected_ids = {id_value(item) for item in ui_doc.Selection.GetElementIds()}
    records = []
    layer_flags = {}
    instances = collect(doc, DB.ImportInstance)
    for instance in instances:
        type_id = id_value(instance.GetTypeId())
        if type_id not in types:
            types[type_id] = cad_type_info(doc.GetElement(instance.GetTypeId()))
        try:
            info = cad_instance_info(instance, view, types[type_id], view_ids, selected_ids)
            records.append(info)
        except Exception as error:
            print(u"CAD ID {0} · ошибка проверки видимости · {1}".format(
                id_value(instance.Id), message(error)))
            continue
        category_id = info["category_id"]
        if category_id is not None and category_id not in layer_flags:
            try:
                layer_flags[category_id] = cad_layers(view, instance.Category)
            except Exception as error:
                layer_flags[category_id] = []
                print(u"CAD ID {0} · ошибка проверки слоёв · {1}".format(info["id"], message(error)))

    print(u"")
    print(u"CAD в документе · {0} экземпляров · {1} в выборке вида".format(len(instances), len(view_ids)))
    for item in sorted(records, key=lambda row: (not row["in_view"], row["id"])):
        flags = []
        if item["in_view"]:
            flags.append(u"в выборке вида")
        if item["selected"]:
            flags.append(u"выделен")
        if item["different_view"]:
            flags.append(u"принадлежит виду {0}".format(item["owner"]))
        if item["hidden"]:
            flags.append(u"экземпляр скрыт")
        if item["category_hidden"]:
            flags.append(u"категория скрыта")
        print(u"  ID {0} · тип {1} · {2} · {3}{4}".format(
            item["id"], item["type_id"], u"связь" if item["linked"] else u"импорт",
            item["name"] or u"—", (u" · " + u", ".join(flags)) if flags else u""))
        states = layer_flags.get(item["category_id"], ())
        if states:
            hidden_layers = [name for name, hidden in states if hidden]
            print(u"    Выключено отдельных слоёв CAD · {0}/{1}".format(len(hidden_layers), len(states)))
            for name, hidden in states:
                if name.lower() in ("layer_elements", "layer_result_values", "layer_result_palette"):
                    print(u"    {0} · {1}".format(name, u"выключен" if hidden else u"включён"))

    print(u"")
    print(u"Типы CAD и пути Revit")
    for number, info in sorted(types.items()):
        status = info["status"] if info["status"] is not None else u"—"
        print(u"  Тип {0} · {1} · ExternalFileReference {2} · статус {3}".format(
            number, info["name"] or u"—", info["external"], status))
        if info["absolute"] or info["saved"]:
            print(u"    Сохранённый путь · {0}".format(info["saved"] or u"—"))
            print(u"    Полный путь · {0}".format(info["absolute"] or u"—"))
        if info["error"]:
            print(u"    Ошибка Revit API · {0}".format(info["error"]))

    print(u"")
    print(u"ИТОГ")
    if not is_plan:
        print(u"Откройте план с подложкой и запустите диагностику на нём.")
        return
    for item in records:
        states = layer_flags.get(item["category_id"], ())
        if states and all(hidden for name, hidden in states):
            item["eligible"] = False
            print(u"CAD ID {0} исключён, все слои выключены.".format(item["id"]))
    chosen, reason, dxf = choose_instance(records, binding)
    print(u"Кандидатов DXF для автовыбора · {0} · ID {1}".format(
        len(dxf), u", ".join(str(item["id"]) for item in dxf) or u"—"))
    if len(records) == 1:
        only = records[0]
        print(u"Единственный CAD · ID {0} · строка, по которой Brush определяет формат · {1}".format(
            only["id"], only["identity"] or u"—"))
    print(u"Решение Brush · {0}".format(reason))
    if chosen is None:
        if dxf:
            print(u"Выделите одну нужную связь САПР на плане и запустите команду снова.")
        elif not view_ids:
            print(u"В выборку активного вида не попал ни один экземпляр CAD.")
        else:
            print(u"Проверьте владельца вида, скрытие и расширение полного пути в строках CAD выше.")
        return

    print(u"Выбран CAD ID {0} · {1}".format(chosen["id"], chosen["name"] or u"—"))
    if not chosen["selected"] and any(item["selected"] for item in records):
        print(u"Brush выбрал другой экземпляр, чем текущий CAD в выделении.")
    if (binding is not None and chosen["unique_id"] == binding[0]
            and not same_text(chosen["identity"], binding[1])):
        print(u"Имя или путь выбранной связи изменились после сохранения привязки.")
    path, origin = choose_path(chosen, binding)
    if path:
        print(u"Исходный DXF · {0} · {1}".format(path, origin))
        probe_dxf(brush, path)
        return

    linked_path = chosen["link_path"]
    if is_dxf(linked_path):
        print(u"Полный путь из связи недоступен для Brush · {0}".format(linked_path))
        probe_dxf(None, linked_path)
    elif linked_path:
        print(u"Путь из связи имеет другой формат · {0}".format(linked_path))
    elif chosen["linked"]:
        print(u"Связь САПР найдена. Revit API не вернул её полный файловый путь.")
    else:
        print(u"Revit определяет выбранный CAD как импорт. Укажите исходный DXF вручную.")
    if binding is not None and chosen["unique_id"] == binding[0]:
        print(u"Путь из привязки · {0} · существует {1}".format(binding[2], File.Exists(binding[2])))


def main():
    ui_doc = __revit__.ActiveUIDocument
    if ui_doc is None:
        print(u"Откройте проект Revit и план с подложкой.")
        return
    diagnose(ui_doc)


if "__revit__" in globals():
    main()
