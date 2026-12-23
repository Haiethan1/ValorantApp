# Image built for the target arch (docs/plans/nas-move.md); the published image is linux-x64 because CI runs on x64. Ubuntu 24.04 base: native SQLite needs glibc, and the app needs ICU and tzdata.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
ARG GIT_SHA=unknown
WORKDIR /src
COPY ValorantApp/ ValorantApp/
RUN dotnet publish ValorantApp -c Release -a $TARGETARCH --self-contained false -p:SourceRevisionId=$GIT_SHA -o /out

# aspnet, not runtime: a dependency needs the ASP.NET Core shared framework.
FROM mcr.microsoft.com/dotnet/aspnet:10.0
LABEL org.opencontainers.image.source=https://github.com/Haiethan1/ValorantApp
WORKDIR /app
COPY --from=build /out .
# myDatabase.db and the logs are relative to the working directory, so /data is the one volume to keep.
RUN mkdir /data && chown $APP_UID /data
WORKDIR /data
USER $APP_UID
ENTRYPOINT ["dotnet", "/app/ValorantApp.dll"]
