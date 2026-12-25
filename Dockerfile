# syntax=docker/dockerfile:1

# Build: restore exactly the locked package versions, then publish. The build runs on the builder's own platform also
# for an arm64 image: the framework-dependent output is the same for every architecture (native libraries such as
# SQLite are included for each), so no emulation is needed. The SDK is the exact version in global.json, because the
# locked version of the implicit Blazor package follows it.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0.405 AS build
WORKDIR /src
COPY .editorconfig global.json Directory.Build.props Directory.Packages.props VERSION ./
COPY src/ src/
RUN dotnet restore src/Timesheet/Timesheet.csproj --locked-mode
RUN dotnet publish src/Timesheet/Timesheet.csproj -c Release --no-restore -o /app -p:UseAppHost=false \
    && mkdir -p /data/keys

# Runtime: a chiseled image (no shell, no package manager) that runs as a non-root user. The "extra" variant
# includes ICU and time zone data, which the Finnish formats and people's time zones need.
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled-extra
WORKDIR /app
COPY --from=build /app .
COPY --from=build --chown=1654:1654 /data /data
ENV ASPNETCORE_HTTP_PORTS=8080 \
    ConnectionStrings__Default="Data Source=/data/timesheet.db" \
    DataProtection__KeysPath=/data/keys
USER 1654
VOLUME /data
EXPOSE 8080
HEALTHCHECK --interval=30s --timeout=5s --start-period=20s --retries=3 \
    CMD ["dotnet", "/app/Timesheet.dll", "--health-check"]
ENTRYPOINT ["dotnet", "Timesheet.dll"]
