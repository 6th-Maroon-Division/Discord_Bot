FROM mcr.microsoft.com/dotnet/sdk:10.0.100 AS build
WORKDIR /source
COPY global.json Directory.Build.props SixMd.Bot.sln ./
COPY src/SixMd.Bot/SixMd.Bot.csproj src/SixMd.Bot/packages.lock.json src/SixMd.Bot/
COPY tests/SixMd.Bot.Tests/SixMd.Bot.Tests.csproj tests/SixMd.Bot.Tests/packages.lock.json tests/SixMd.Bot.Tests/
RUN dotnet restore SixMd.Bot.sln --locked-mode
COPY src/ src/
COPY tests/ tests/
COPY contracts/discord-settings-cases.json contracts/
RUN dotnet build SixMd.Bot.sln -c Release --no-restore -m:1 && dotnet run --project tests/SixMd.Bot.Tests -c Release --no-build
RUN dotnet publish src/SixMd.Bot/SixMd.Bot.csproj -c Release --no-restore -o /out

FROM mcr.microsoft.com/dotnet/runtime:10.0.0
WORKDIR /app
COPY --from=build /out/ ./
RUN mkdir -p /app/state && chown -R 10001:10001 /app
USER 10001:10001
VOLUME ["/app/state"]
ENTRYPOINT ["dotnet", "/app/SixMd.Bot.dll"]
