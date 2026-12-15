# The firmware's PC-side tests in the same image as the CI's firmware job: python:3.13-slim, g++, the system's mbedTLS
# (for test_auth in native_crypto) and PlatformIO. Built and run by tools/firmware-tests.sh.
FROM python:3.13-slim
RUN apt-get update -qq \
    && apt-get install -y -qq --no-install-recommends g++ git libmbedtls-dev > /dev/null \
    && rm -rf /var/lib/apt/lists/* \
    && pip install -q --no-cache-dir platformio
