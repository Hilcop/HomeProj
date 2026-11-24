using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

public static class GeoObjectEndpoints
{
    static readonly GeoJsonReader Reader = new();
    static readonly GeoJsonWriter Writer = new();

    public static void MapGeoObjects(this WebApplication app)
    {
        var g = app.MapGroup("/api/objects");

        g.MapGet("/", async (AppDbContext db, string? q, string? category, string? type) =>
        {
            var list = await db.GeoObjects.AsNoTracking().OrderBy(o => o.Id).ToListAsync();
            IEnumerable<GeoObject> res = list;

            // Поиск по названию или коду без учёта регистра
            var text = q?.Trim();
            if (!string.IsNullOrEmpty(text))
                res = res.Where(o =>
                    o.Name.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                    o.Code.Contains(text, StringComparison.OrdinalIgnoreCase));

            if (!string.IsNullOrWhiteSpace(category))
                res = res.Where(o => o.Category == category);

            if (!string.IsNullOrWhiteSpace(type))
                res = res.Where(o => GeometryKind(o.Geometry) == type.ToLowerInvariant());

            return res.Select(ToDto);
        });

        g.MapGet("/{id:int}", async (int id, AppDbContext db) =>
            await db.GeoObjects.FindAsync(id) is { } o
                ? Results.Ok(ToDto(o))
                : Results.NotFound(new { error = "Объект не найден" }));

        g.MapPost("/", async (GeoObjectDto dto, AppDbContext db) =>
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
                UpdatedAt = now
            };
            db.GeoObjects.Add(entity);
            await db.SaveChangesAsync();
            return Results.Created($"/api/objects/{entity.Id}", ToDto(entity));
        });

        g.MapPut("/{id:int}", async (int id, GeoObjectDto dto, AppDbContext db) =>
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
            await db.SaveChangesAsync();
            return Results.Ok(ToDto(entity));
        });

        g.MapDelete("/{id:int}", async (int id, AppDbContext db) =>
        {
            var entity = await db.GeoObjects.FindAsync(id);
            if (entity is null) return Results.NotFound(new { error = "Объект не найден" });
            db.GeoObjects.Remove(entity);
            await db.SaveChangesAsync();
            return Results.NoContent();
        });
    }
    static string GeometryKind(Geometry g) => g.GeometryType switch
    {
        "Point" or "MultiPoint" => "point",
        "LineString" or "LinearRing" or "MultiLineString" => "line",
        "Polygon" or "MultiPolygon" => "polygon",
        _ => "other"
    };

    static string? Validate(GeoObjectDto dto, out Geometry? geometry)
    {
        geometry = null;
        if (string.IsNullOrWhiteSpace(dto.Code)) return "Код объекта обязателен";
        if (string.IsNullOrWhiteSpace(dto.Name)) return "Название обязательно";
        if (string.IsNullOrWhiteSpace(dto.Category)) return "Категория обязательна";
        if (dto.Geometry.ValueKind != JsonValueKind.Object) return "Не передана геометрия";

        try { geometry = Reader.Read<Geometry>(dto.Geometry.GetRawText()); }
        catch { return "Геометрия не является корректным GeoJSON"; }

        if (geometry is null) return "Геометрия не является корректным GeoJSON";
        geometry.SRID = 4326;
        return null;
    }

    static GeoObjectDto ToDto(GeoObject o)
    {
        using var doc = JsonDocument.Parse(Writer.Write(o.Geometry));
        return new GeoObjectDto(o.Id, o.Code, o.Name, o.Category, o.Description,
            doc.RootElement.Clone(), o.CreatedAt, o.UpdatedAt);
    }
}