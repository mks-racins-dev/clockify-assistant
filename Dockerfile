FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY ClockifyAssistant.slnx ./
COPY src/ClockifyAssistant.Domain/*.csproj src/ClockifyAssistant.Domain/
COPY src/ClockifyAssistant.Application/*.csproj src/ClockifyAssistant.Application/
COPY src/ClockifyAssistant.Infrastructure/*.csproj src/ClockifyAssistant.Infrastructure/
COPY src/ClockifyAssistant.Host/*.csproj src/ClockifyAssistant.Host/
RUN dotnet restore src/ClockifyAssistant.Host/ClockifyAssistant.Host.csproj
COPY src/ src/
RUN dotnet publish src/ClockifyAssistant.Host/ClockifyAssistant.Host.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
ENV ASPNETCORE_URLS=http://0.0.0.0:8080 \
    DOTNET_gcServer=0 \
    TZ=Europe/Riga
COPY --from=build /app .
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "ClockifyAssistant.Host.dll"]
