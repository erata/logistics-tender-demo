FROM mcr.microsoft.com/dotnet/sdk:11.0.101 AS build
WORKDIR /repo

# Project and lock files first: the restore layer is reused until a dependency changes.
COPY global.json Directory.Build.props Directory.Packages.props .editorconfig ./
COPY src/LogisticsTenderDemo.Core/LogisticsTenderDemo.Core.csproj src/LogisticsTenderDemo.Core/packages.lock.json src/LogisticsTenderDemo.Core/
COPY src/LogisticsTenderDemo/LogisticsTenderDemo.csproj src/LogisticsTenderDemo/packages.lock.json src/LogisticsTenderDemo/
RUN dotnet restore src/LogisticsTenderDemo --locked-mode

COPY src src
RUN dotnet publish src/LogisticsTenderDemo -c Release -o /app --no-restore /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0.16 AS final
WORKDIR /app
COPY --from=build /app .
# Numeric user of the official image (1654), so Kubernetes can verify "runAsNonRoot".
USER $APP_UID
EXPOSE 8080
# The image has no curl. The app contains its own probe.
HEALTHCHECK --interval=10s --timeout=5s --start-period=20s --retries=6 \
    CMD ["dotnet", "LogisticsTenderDemo.dll", "healthcheck"]
ENTRYPOINT ["dotnet", "LogisticsTenderDemo.dll"]
