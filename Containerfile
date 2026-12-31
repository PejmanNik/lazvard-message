FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build-env
WORKDIR /App
COPY ./src ./src
COPY ./README.md ./README.md
RUN dotnet restore src/Lazvard.Message.Cli
ARG VERSION=0.0.0-dev
# the entry point needs the dll, so it can't be a single file
RUN dotnet publish src/Lazvard.Message.Cli -c Release -o out -p:PublishSingleFile=false -p:Version=$VERSION
RUN mkdir -p out/config

FROM mcr.microsoft.com/dotnet/aspnet:11.0
WORKDIR /App
COPY --from=build-env /App/out .
ENTRYPOINT ["dotnet", "Lazvard.Message.Cli.dll", "-s", "-c",  "./config/config.toml"]