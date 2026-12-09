using System.Net.Http.Json;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NetTopologySuite.Operation.Valid;   // IsValidOp: проверка геометрии

// API для работы с пространственными объектами.
// Подключается в Program.cs одной строкой: app.MapGeoObjects();
public static class GeoObjectEndpoints
{
    const long MaxImportBytes = 5 * 1024 * 1024;   // максимальный размер файла импорта: 5 МБ

    const string UnreadableGeometry =
        "геометрия не прочитана. Проверьте формат GeoJSON: координаты задаются как " +
        "[долгота, широта], контур полигона должен быть замкнут";

    static readonly GeoJsonReader Reader = new();   // GeoJSON-текст -> Geometry
    static readonly GeoJsonWriter Writer = new();   // Geometry -> GeoJSON-текст

    // Настройки записи файла экспорта: с отступами и кириллицей без \uXXXX
    static readonly JsonSerializerOptions ExportOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static void MapGeoObjects(this WebApplication app)
    {
        var g = app.MapGroup("/api/objects").RequireAuthorization();

        // GET /api/objects?q=...&category=...&type=point|line|polygon : список объектов
        g.MapGet("/", async (AppDbContext db, string? q, string? category, string? type) =>
        {
            var res = await LoadFiltered(db, q, category, type);
            return res.Select(ToDto);
        });

        // GET /api/objects/export?... : выгрузка в GeoJSON (с теми же фильтрами, что и список)
        g.MapGet("/export", async (AppDbContext db, string? q, string? category, string? type) =>
        {
            var res = await LoadFiltered(db, q, category, type);

            var features = res.Select(o => new
            {
                type = "Feature",
                geometry = ToGeometryElement(o.Geometry),
                properties = new
                {
                    code = o.Code,
                    name = o.Name,
                    category = o.Category,
                    description = o.Description,
                    createdAt = o.CreatedAt,
                    updatedAt = o.UpdatedAt
                }
            }).ToList();

            var json = JsonSerializer.Serialize(
                new { type = "FeatureCollection", features }, ExportOptions);

            var fileName = $"objects-{DateTime.Now:yyyy-MM-dd-HHmm}.geojson";
            // Имя файла в ответе заставляет браузер скачать файл, а не показать его
            return Results.File(Encoding.UTF8.GetBytes(json), "application/geo+json", fileName);
        });

        // GET /api/objects/weather?lat=...&lon=... : прокси Google Weather API.
        // Ключ хранится на сервере: appsettings.json GoogleWeather:ApiKey или env GOOGLE_WEATHER_API_KEY.
        g.MapGet("/weather", async (double lat, double lon, IConfiguration config) =>
        {
            if (!double.IsFinite(lat) || !double.IsFinite(lon) || lat < -90 || lat > 90 || lon < -180 || lon > 180)
                return Results.BadRequest(new { error = "Координаты вне допустимого диапазона" });

            var key = config["GoogleWeather:ApiKey"] ?? config["GOOGLE_WEATHER_API_KEY"];
            if (string.IsNullOrWhiteSpace(key))
                return Results.Problem("Не настроен Google Weather API key. Укажите GoogleWeather:ApiKey в конфигурации сервера.", statusCode: 503);

            var url = "https://weather.googleapis.com/v1/currentConditions:lookup" +
                $"?key={Uri.EscapeDataString(key)}&location.latitude={lat.ToString(System.Globalization.CultureInfo.InvariantCulture)}" +
                $"&location.longitude={lon.ToString(System.Globalization.CultureInfo.InvariantCulture)}&languageCode=ru";
            using var client = new HttpClient();
            using var response = await client.GetAsync(url);
            if (!response.IsSuccessStatusCode)
                return Results.Problem("Google Weather API вернул ошибку: " + (int)response.StatusCode, statusCode: 502);

            var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
            return Results.Ok(payload);
        });

        // POST /api/objects/import : загрузка FeatureCollection (тело запроса = текст файла)
        g.MapPost("/import", async (HttpRequest req, AppDbContext db, ClaimsPrincipal user) =>
        {
            // Ограничение размера: сначала по заголовку, потом по реальному объёму данных
            if (req.ContentLength > MaxImportBytes)
                return Results.Json(new { error = "Файл больше 5 МБ" }, statusCode: 413);

            using var ms = new MemoryStream();
            var buffer = new byte[81920];
            int read;
            while ((read = await req.Body.ReadAsync(buffer)) > 0)
            {
                ms.Write(buffer, 0, read);
                if (ms.Length > MaxImportBytes)
                    return Results.Json(new { error = "Файл больше 5 МБ" }, statusCode: 413);
            }

            JsonDocument doc;
            try { doc = JsonDocument.Parse(ms.ToArray()); }
            catch { return Results.BadRequest(new { error = "Файл не является корректным JSON" }); }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object ||
                    !root.TryGetProperty("type", out var rootType) ||
                    rootType.ValueKind != JsonValueKind.String ||
                    rootType.GetString() != "FeatureCollection" ||
                    !root.TryGetProperty("features", out var features) ||
                    features.ValueKind != JsonValueKind.Array)
                    return Results.BadRequest(new { error = "Ожидается GeoJSON формата FeatureCollection" });

                var errors = new List<string>();
                var toAdd = new List<GeoObject>();
                var seen = new Dictionary<string, int>();   // код -> номер объекта в файле
                var existing = (await db.GeoObjects.Select(o => o.Code).ToListAsync()).ToHashSet();
                var now = DateTime.UtcNow;
                var n = 0;

                // Проверяем ВСЕ объекты и собираем ошибки, ничего не сохраняя
                foreach (var f in features.EnumerateArray())
                {
                    n++;
                    if (f.ValueKind != JsonValueKind.Object)
                    {
                        errors.Add($"Объект №{n}: элемент списка features не является объектом");
                        continue;
                    }

                    var code = Prop(f, "code")?.Trim();
                    var name = Prop(f, "name")?.Trim();
                    var category = Prop(f, "category")?.Trim();
                    var label = string.IsNullOrEmpty(code) ? $"Объект №{n}" : $"Объект №{n} ({code})";

                    f.TryGetProperty("geometry", out var geom);   // если нет, будет «не передана геометрия»
                    var ok = true;

                    var reason = ValidateCore(code, name, category, geom, out var geometry);
                    if (reason is not null) { errors.Add($"{label}: {reason}"); ok = false; }

                    if (!string.IsNullOrEmpty(code))
                    {
                        if (seen.TryGetValue(code, out var first))
                        {
                            errors.Add($"{label}: код {code} повторяется в файле (уже есть в объекте №{first})");
                            ok = false;
                        }
                        else seen[code] = n;

                        if (existing.Contains(code))
                        {
                            errors.Add($"{label}: объект с кодом {code} уже есть в базе");
                            ok = false;
                        }
                    }

                    if (ok)
                        toAdd.Add(new GeoObject
                        {
                            Code = code!, Name = name!, Category = category!,
                            Description = Prop(f, "description"),
                            Geometry = geometry!, CreatedAt = now, UpdatedAt = now, UpdatedBy = user.Identity?.Name
                        });
                }

                if (n == 0) return Results.BadRequest(new { error = "В файле нет объектов" });

                // Хотя бы одна ошибка: отклоняем весь импорт, в базу не попадает ничего
                if (errors.Count > 0)
                {
                    var shown = errors.Take(100).ToList();
                    if (errors.Count > 100) shown.Add($"… и ещё ошибок: {errors.Count - 100}");
                    return Results.BadRequest(new
                    {
                        error = $"Импорт отклонён, найдено ошибок: {errors.Count}",
                        errors = shown
                    });
                }

                // Ошибок нет: добавляем всё одним сохранением (это одна транзакция)
                db.GeoObjects.AddRange(toAdd);
                await db.SaveChangesAsync();
                return Results.Ok(new { imported = toAdd.Count });
            }
        }).RequireAuthorization("EditorOnly");

        g.MapGet("/{id:int}", async (int id, AppDbContext db) =>
            await db.GeoObjects.FindAsync(id) is { } o
                ? Results.Ok(ToDto(o))
                : Results.NotFound(new { error = "Объект не найден" }));

        g.MapPost("/", async (GeoObjectDto dto, AppDbContext db, ClaimsPrincipal user) =>
        {
            var error = Validate(dto, out var geometry);
            if (error is not null) return Results.BadRequest(new { error });

            var code = dto.Code.Trim();
            if (await db.GeoObjects.AnyAsync(o => o.Code == code))
                return Results.Conflict(new { error = $"Объект с кодом {code} уже существует" });

            var now = DateTime.UtcNow;
            var entity = new GeoObject
            {
                Code = code,
                Name = dto.Name.Trim(),
                Category = dto.Category.Trim(),
                Description = dto.Description,
                Geometry = geometry!,
                CreatedAt = now,
                UpdatedAt = now,
                UpdatedBy = user.Identity?.Name
            };
            db.GeoObjects.Add(entity);
            await db.SaveChangesAsync();
            return Results.Created($"/api/objects/{entity.Id}", ToDto(entity));
        }).RequireAuthorization("EditorOnly");

        g.MapPut("/{id:int}", async (int id, GeoObjectDto dto, AppDbContext db, ClaimsPrincipal user) =>
        {
            var entity = await db.GeoObjects.FindAsync(id);
            if (entity is null) return Results.NotFound(new { error = "Объект не найден" });

            var error = Validate(dto, out var geometry);
            if (error is not null) return Results.BadRequest(new { error });

            var code = dto.Code.Trim();
            if (await db.GeoObjects.AnyAsync(o => o.Code == code && o.Id != id))
                return Results.Conflict(new { error = $"Объект с кодом {code} уже существует" });

            entity.Code = code;
            entity.Name = dto.Name.Trim();
            entity.Category = dto.Category.Trim();
            entity.Description = dto.Description;
            entity.Geometry = geometry!;
            entity.UpdatedAt = DateTime.UtcNow;
            entity.UpdatedBy = user.Identity?.Name;
            await db.SaveChangesAsync();
            return Results.Ok(ToDto(entity));
        }).RequireAuthorization("EditorOnly");

        g.MapDelete("/{id:int}", async (int id, AppDbContext db) =>
        {
            var entity = await db.GeoObjects.FindAsync(id);
            if (entity is null) return Results.NotFound(new { error = "Объект не найден" });
            db.GeoObjects.Remove(entity);
            await db.SaveChangesAsync();
            return Results.NoContent();
        }).RequireAuthorization("EditorOnly");
    }

    // Загрузка объектов с поиском и фильтрами (общая для списка и экспорта).
    // Фильтрация идёт в памяти: так поиск по кириллице не зависит от регистра в SQLite.
    static async Task<List<GeoObject>> LoadFiltered(AppDbContext db, string? q, string? category, string? type)
    {
        var list = await db.GeoObjects.AsNoTracking().OrderBy(o => o.Id).ToListAsync();
        IEnumerable<GeoObject> res = list;

        var text = q?.Trim();
        if (!string.IsNullOrEmpty(text))
            res = res.Where(o =>
                o.Name.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                o.Code.Contains(text, StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrWhiteSpace(category))
            res = res.Where(o => o.Category == category);

        if (!string.IsNullOrWhiteSpace(type))
        {
            var kind = type.ToLowerInvariant();
            res = res.Where(o => GeometryKind(o.Geometry) == kind);
        }
        return res.ToList();
    }

    // Читает текстовое свойство из properties объекта GeoJSON (строка или число)
    static string? Prop(JsonElement feature, string name)
    {
        if (!feature.TryGetProperty("properties", out var p) || p.ValueKind != JsonValueKind.Object)
            return null;
        if (!p.TryGetProperty(name, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.GetRawText(),
            _ => null
        };
    }

    // Проверка для обычного сохранения: добавляет к причине название объекта.
    // Пример: «Объект ZONE-005 не сохранён: контур полигона пересекает сам себя»
    static string? Validate(GeoObjectDto dto, out Geometry? geometry)
    {
        var reason = ValidateCore(dto.Code, dto.Name, dto.Category, dto.Geometry, out geometry);
        if (reason is null) return null;

        var label = string.IsNullOrWhiteSpace(dto.Code) ? "Объект" : $"Объект {dto.Code.Trim()}";
        return $"{label} не сохранён: {reason}";
    }

    // Общая проверка для сохранения и импорта. Возвращает причину ошибки или null.
    static string? ValidateCore(string? code, string? name, string? category,
                                JsonElement geometryJson, out Geometry? geometry)
    {
        geometry = null;

        if (string.IsNullOrWhiteSpace(code)) return "код объекта обязателен";
        if (string.IsNullOrWhiteSpace(name)) return "название обязательно";
        if (string.IsNullOrWhiteSpace(category)) return "категория обязательна";
        if (geometryJson.ValueKind != JsonValueKind.Object) return "не передана геометрия";

        Geometry? parsed;
        try { parsed = Reader.Read<Geometry>(geometryJson.GetRawText()); }
        catch { return UnreadableGeometry; }
        if (parsed is null) return UnreadableGeometry;

        var reason = CheckGeometry(parsed);
        if (reason is not null) return reason;

        parsed.SRID = 4326;   // WGS 84
        geometry = parsed;
        return null;
    }

    // Проверка самой геометрии. Возвращает причину ошибки или null, если всё корректно.
    static string? CheckGeometry(Geometry g)
    {
        if (g.IsEmpty) return "геометрия пустая";

        if (g is not (Point or LineString or Polygon))
            return $"тип геометрии {g.GeometryType} не поддерживается (нужна точка, линия или полигон)";

        foreach (var c in g.Coordinates)
        {
            if (double.IsNaN(c.X) || double.IsInfinity(c.X) ||
                double.IsNaN(c.Y) || double.IsInfinity(c.Y))
                return "координаты должны быть числами";
            if (c.X < -180 || c.X > 180)
                return $"долгота {c.X} вне диапазона от -180 до 180";
            if (c.Y < -90 || c.Y > 90)
                return $"широта {c.Y} вне диапазона от -90 до 90 " +
                       "(проверьте порядок координат: сначала долгота, потом широта)";
        }

        if (g is LineString line &&
            line.Coordinates.Select(c => (c.X, c.Y)).Distinct().Count() < 2)
            return "линия должна содержать не менее двух различных точек";

        var error = new IsValidOp(g).ValidationError;
        if (error is null) return null;

        return error.ErrorType switch
        {
            TopologyValidationErrors.SelfIntersection or
            TopologyValidationErrors.RingSelfIntersection
                => "контур полигона пересекает сам себя",
            TopologyValidationErrors.RingNotClosed
                => "контур полигона не замкнут",
            TopologyValidationErrors.TooFewPoints
                => "слишком мало точек: в контуре полигона их должно быть не меньше трёх разных",
            TopologyValidationErrors.HoleOutsideShell
                => "отверстие полигона выходит за его внешний контур",
            _ => $"геометрия некорректна ({error.Message})"
        };
    }

    // Тип геометрии для фильтра: point, line или polygon
    static string GeometryKind(Geometry g) => g.GeometryType switch
    {
        "Point" or "MultiPoint" => "point",
        "LineString" or "LinearRing" or "MultiLineString" => "line",
        "Polygon" or "MultiPolygon" => "polygon",
        _ => "other"
    };

    // Geometry -> JsonElement (чтобы вкладывать геометрию в JSON как объект, а не как строку)
    static JsonElement ToGeometryElement(Geometry g)
    {
        using var doc = JsonDocument.Parse(Writer.Write(g));
        return doc.RootElement.Clone();   // Clone: doc освободится при выходе из метода
    }

    // Сущность из БД -> DTO для браузера
    static GeoObjectDto ToDto(GeoObject o) =>
        new(o.Id, o.Code, o.Name, o.Category, o.Description,
            ToGeometryElement(o.Geometry), o.CreatedAt, o.UpdatedAt, o.UpdatedBy);
}
