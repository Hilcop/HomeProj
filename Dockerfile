# ---------- Этап 1: сборка ----------
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Сначала копируем только файл проекта и восстанавливаем пакеты:
# пока проект не менялся, этот слой берётся из кэша, и сборка идёт быстрее
COPY *.csproj ./
RUN dotnet restore

# Затем копируем остальной код и публикуем.
# AssemblyName=app: так результат всегда называется app.dll,
# и Dockerfile не зависит от названия проекта
COPY . .
RUN dotnet publish -c Release -o /app/publish -p:AssemblyName=app

# ---------- Этап 2: запуск ----------
# В финальный образ попадает только среда выполнения без SDK, он получается меньше
FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app/publish .

# Папка для файла базы SQLite; к ней подключается том из docker-compose.yml
RUN mkdir -p /data

# Приложение слушает порт 8080 (так настроены образы .NET по умолчанию)
EXPOSE 8080

# Строка подключения по умолчанию. Её можно переопределить переменной окружения
ENV ConnectionStrings__Default="Data Source=/data/gis.db"

ENTRYPOINT ["dotnet", "app.dll"]
