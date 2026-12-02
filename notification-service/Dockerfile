# Giai đoạn 1: Build ứng dụng với .NET 8 SDK
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src

COPY NotificationService.csproj ./
RUN dotnet restore NotificationService.csproj

COPY . ./
RUN dotnet publish NotificationService.csproj -c Release -o /app/publish /p:UseAppHost=false

# Giai đoạn 2: Chạy ứng dụng trên ASP.NET Core Runtime gọn nhẹ
FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS runtime
WORKDIR /app

ENV ASPNETCORE_URLS=http://+:8080 \
    DOTNET_RUNNING_IN_CONTAINER=true

EXPOSE 8080

COPY --from=build /app/publish ./

ENTRYPOINT ["dotnet", "NotificationService.dll"]