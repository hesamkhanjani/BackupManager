FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/BackupManager.csproj src/
RUN dotnet restore src/BackupManager.csproj
COPY src/ src/
RUN dotnet publish src/BackupManager.csproj -c Release -o /app \
 && test -f /app/wwwroot/_framework/blazor.web.js

FROM mcr.microsoft.com/dotnet/aspnet:10.0
ARG PG_CLIENT_VERSION=18
ARG MONGO_TOOLS_VERSION=100.13.0
ARG TARGETARCH
RUN apt-get update \
 && apt-get install -y --no-install-recommends ca-certificates curl tzdata \
 && install -d /usr/share/postgresql-common/pgdg \
 && curl -fsSL https://www.postgresql.org/media/keys/ACCC4CF8.asc -o /usr/share/postgresql-common/pgdg/apt.postgresql.org.asc \
 && . /etc/os-release \
 && echo "deb [signed-by=/usr/share/postgresql-common/pgdg/apt.postgresql.org.asc] https://apt.postgresql.org/pub/repos/apt ${VERSION_CODENAME}-pgdg main" > /etc/apt/sources.list.d/pgdg.list \
 && apt-get update \
 && apt-get install -y --no-install-recommends postgresql-client-${PG_CLIENT_VERSION} mariadb-client \
 && rm -rf /var/lib/apt/lists/* \
 && case "${TARGETARCH:-amd64}" in arm64) mongo_os=ubuntu2204-arm64 ;; *) mongo_os=debian12-x86_64 ;; esac \
 && curl -fsSL "https://fastdl.mongodb.org/tools/db/mongodb-database-tools-${mongo_os}-${MONGO_TOOLS_VERSION}.tgz" -o /tmp/mongo-tools.tgz \
 && tar -xzf /tmp/mongo-tools.tgz -C /tmp \
 && install -m 755 /tmp/mongodb-database-tools-*/bin/mongodump /tmp/mongodb-database-tools-*/bin/mongorestore /usr/local/bin/ \
 && rm -rf /tmp/mongo-tools.tgz /tmp/mongodb-database-tools-* \
 && mongodump --version

WORKDIR /app
COPY --from=build /app .
RUN mkdir -p /app/data && chown -R app:app /app/data
USER app

ENV ASPNETCORE_URLS=http://+:5080
EXPOSE 5080
VOLUME ["/app/data"]
ENTRYPOINT ["dotnet", "BackupManager.dll"]
