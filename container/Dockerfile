# The native snap binary on distroless: glibc, OpenSSL and the CA certificates it needs to reach the GitHub API, and no shell.
# The binaries are the ones the release's AOT jobs packed (see .github/workflows/ci.yml); nothing is compiled here.
FROM gcr.io/distroless/cc-debian12:nonroot@sha256:9dac0a79194e45a7da0158a9c6da57b217585af0786db3845d1f0ec1a0dd182f
ARG TARGETARCH
COPY --chmod=0755 linux-${TARGETARCH}/snap /usr/local/bin/snap
# Root, as GitHub's guidance for a Docker action: the workspace it writes the report into belongs to the runner's user, and a fixed
# uid in the image would not be able to write to it.
USER 0:0
ENTRYPOINT ["/usr/local/bin/snap"]
