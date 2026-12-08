FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /repo
COPY Directory.Build.props ./
COPY src/ ./src/
RUN dotnet restore src/Dorc.Api/Dorc.Api.csproj
RUN dotnet publish src/Dorc.Api/Dorc.Api.csproj \
    --configuration Release \
    --no-restore \
    --output /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS final
WORKDIR /app
COPY --from=build /app/publish .
RUN mkdir -p /var/log/dorc && chown "$APP_UID:$APP_UID" /var/log/dorc
ENV Serilog__WriteTo__0__Args__path=/var/log/dorc/Dorc.Api.log
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "Dorc.Api.dll"]
