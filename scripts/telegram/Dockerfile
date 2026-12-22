FROM debian:bookworm-slim AS build
RUN apt-get update && apt-get install -y --no-install-recommends build-essential libssl-dev zlib1g-dev python3 git
WORKDIR /src
COPY source.tar patch.py ./
RUN tar xf source.tar && python3 patch.py && make -j2 COMMIT=69f2f083b57bbd94932cb9f4f32155f33e719ff1
FROM scratch
COPY --from=build /src/objs/bin/mtproto-proxy /fp-mtproxy
