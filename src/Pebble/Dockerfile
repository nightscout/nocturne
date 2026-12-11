# Pebble SDK build and emulator image. The SDK does not run on Windows, and the emulator needs
# glibc 2.38 or newer, so this follows Core Devices' devcontainer (coredevices/codespaces-pebble):
# Ubuntu noble, Node for the PebbleKit JS bundle, uv for pebble-tool. Rust builds the watch code
# for thumbv7m-none-eabi, the Cortex-M3 target the SDK compiles every platform for. Xvfb gives
# the emulator a display to draw on when it runs headless.
FROM ubuntu:24.04

ARG PEBBLE_TOOL_VERSION=5.3.3
ARG PEBBLE_SDK_VERSION=4.44
# Keep in step with watch/rust-toolchain.toml.
ARG RUST_TOOLCHAIN=1.99.0

ENV DEBIAN_FRONTEND=noninteractive \
    PATH=/root/.local/bin:$PATH \
    UV_PYTHON_PREFERENCE=only-managed

RUN apt-get update && apt-get install -y --no-install-recommends \
        build-essential ca-certificates curl git nodejs npm \
        libsdl2-2.0-0 libglib2.0-0 libpixman-1-0 zlib1g libsndio7.0 xvfb \
    && rm -rf /var/lib/apt/lists/*

RUN curl -LsSf https://astral.sh/uv/install.sh | sh \
    && uv tool install "pebble-tool==${PEBBLE_TOOL_VERSION}" --python 3.13 \
    && yes | pebble sdk install "${PEBBLE_SDK_VERSION}"

RUN curl -sSf https://sh.rustup.rs | sh -s -- -y --profile minimal --default-toolchain "${RUST_TOOLCHAIN}"         --target thumbv7m-none-eabi --component clippy,rustfmt

ENV PATH=/root/.cargo/bin:/root/.local/share/pebble-sdk/SDKs/current/toolchain/arm-none-eabi/bin:$PATH

WORKDIR /app
