.PHONY: all build agent mcp dev clean test launcher proto rg

VERSION ?= $(shell git describe --tags --always --dirty 2>/dev/null | sed 's/^v//' || echo dev)
LDFLAGS := -X main.version=$(VERSION)

# Vendored ripgrep: the Grep capability prefers rg; fetch-rg.sh pins the
# version and checksums and caches in bin/. Failure is a warning, never a
# build error — Grep stays functional on the POSIX grep fallback.
rg:
	@scripts/fetch-rg.sh bin || echo "warning: vendored ripgrep unavailable; Grep will use the grep fallback"

# Unified binary (preferred)
build: rg
	go build -ldflags "$(LDFLAGS)" -o bin/cercano ./cmd/cercano
	@scripts/codesign-if-available.sh --development bin/cercano

# Legacy binaries (kept for backwards compatibility)
all: build agent mcp

agent:
	go build -o bin/agent ./cmd/agent

mcp:
	go build -o bin/cercano-mcp ./cmd/mcp

# Dev workflow: build + restart
dev: build
	@pkill -f 'bin/cercano' 2>/dev/null || true
	@sleep 0.5
	@echo "Starting cercano..."
	@bin/cercano &
	@echo "Ready. Use /mcp to reconnect Claude Code."

# Regenerate protobuf Go bindings from source/proto/agent.proto.
# The script is the single source of truth; this is just a convenience alias.
proto:
	../proto/generate.sh

# Explicit install/update: make launcher LAUNCHER_DEST=/absolute/path/cercano
launcher:
	@test -n "$(LAUNCHER_DEST)" || { echo 'LAUNCHER_DEST must name an explicit absolute path' >&2; exit 2; }
	scripts/install-launcher.sh --destination "$(LAUNCHER_DEST)"

clean:
	rm -f bin/agent bin/cercano-mcp bin/cercano

test:
	go test ./...
