FROM mcr.microsoft.com/dotnet/sdk:10.0-noble-aot AS build
WORKDIR /source
COPY . .
RUN dotnet publish src/Textile -c Release -p:PublishAot=true --use-current-runtime -o /out

# No shell or package manager, and a user without privileges. Schedules need the time zones of "extra".
FROM mcr.microsoft.com/dotnet/runtime-deps:10.0-noble-chiseled-extra
WORKDIR /app
COPY --from=build /out/textile /out/libe_sqlite3.so LICENSE ./
EXPOSE 5080
# A container's loopback address cannot be published, so the port must be limited when running it.
ENTRYPOINT ["/app/textile", "serve", "--listen", "0.0.0.0"]
