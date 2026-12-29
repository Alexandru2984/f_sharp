# ---- build ----
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY src/FinanceAnomalyDetector/FinanceAnomalyDetector.fsproj src/FinanceAnomalyDetector/
COPY global.json Directory.Build.props Directory.Build.targets ./
COPY src/FinanceAnomalyDetector/packages.lock.json src/FinanceAnomalyDetector/
RUN dotnet restore src/FinanceAnomalyDetector/FinanceAnomalyDetector.fsproj --locked-mode

COPY src/ src/
RUN dotnet publish src/FinanceAnomalyDetector/FinanceAnomalyDetector.fsproj -c Release --no-restore -o /app/publish

# ---- runtime ----
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

COPY --from=build /app/publish .
COPY public/ ./public/

ENV ASPNETCORE_URLS=http://0.0.0.0:8080 \
    DB_PATH=/data/finance.db \
    PUBLIC_DIR=/app/public

RUN mkdir -p /data && chown app:app /data && chmod 700 /data
USER app

VOLUME /data
EXPOSE 8080

ENTRYPOINT ["dotnet", "FinanceAnomalyDetector.dll"]
