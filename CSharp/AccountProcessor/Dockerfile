# Linux image for AccountProcessor. Build/run via docker compose (see README.md "Running in Docker").

FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src

# Pre-restore NuGet packages (layer cached unless a project file changes).
# Directory.Build.props holds TargetFramework etc, so it must be present for restore.
COPY Directory.Build.props ./
COPY AccountProcessor/AccountProcessor.csproj AccountProcessor/
COPY AccountProcessor.Client/AccountProcessor.Client.csproj AccountProcessor.Client/
COPY AccountProcessor.Core/AccountProcessor.Core.csproj AccountProcessor.Core/
RUN dotnet restore AccountProcessor/AccountProcessor.csproj

COPY AccountProcessor/ AccountProcessor/
COPY AccountProcessor.Client/ AccountProcessor.Client/
COPY AccountProcessor.Core/ AccountProcessor.Core/
# No --no-restore: the SDK only adds the package holding _framework/blazor.web.js when it sees .razor files,
# which are absent during the csproj-only restore above. Without it the UI renders but nothing is interactive.
RUN dotnet publish AccountProcessor/AccountProcessor.csproj -c Release -o /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS final
WORKDIR /app

# Mount point for the live Google Drive folder, and a home for Data Protection keys (kept in a volume across restarts)
RUN mkdir -p /data /home/app/.aspnet/DataProtection-Keys \
    && chown -R app:app /data /home/app/.aspnet

COPY --from=build /app/publish .

ENV ASPNETCORE_HTTP_PORTS=8080 \
    ACCOUNTPROCESSOR_MODEL_PATH=/data/MatchModel.json \
    LANG=en_GB.UTF-8 \
    LC_ALL=en_GB.UTF-8 \
    TZ=Europe/London

EXPOSE 8080
USER app
ENTRYPOINT ["dotnet", "AccountProcessor.dll"]
