# Makefile for AutomarketPro Plugin
# Usage: make build    - Build and deploy the plugin
#        make clean    - Clean build artifacts
#        make deploy   - Just copy files (after building)

# Project settings
PROJECT_NAME = AutomarketPro
CSPROJ = $(PROJECT_NAME).csproj
DLL_NAME = $(PROJECT_NAME).dll
JSON_NAME = $(PROJECT_NAME).json

# Build directories
BUILD_DIR = bin/Debug
BUILD_DLL = $(BUILD_DIR)/$(DLL_NAME)
BUILD_JSON = $(BUILD_DIR)/$(JSON_NAME)

# Source files
SOURCE_JSON = $(JSON_NAME)

# Plugin installation directory, per OS. Override with: make build PLUGIN_DIR=/path/to/dir
# or set it in an untracked Makefile.local (e.g. PLUGIN_DIR = $(HOME)/DevPlugins/AutomarketPro).
-include Makefile.local
UNAME_S := $(shell uname -s 2>/dev/null)
ifeq ($(UNAME_S),Darwin)
PLUGIN_DIR ?= $(HOME)/Library/Application Support/XIV on Mac/dalamud/Hooks/dev/plugins
else ifeq ($(UNAME_S),Linux)
PLUGIN_DIR ?= $(HOME)/.xlcore/devPlugins/$(PROJECT_NAME)
else
PLUGIN_DIR ?= $(APPDATA)/XIVLauncher/devPlugins/$(PROJECT_NAME)
endif
# Files the plugin needs at runtime (main DLL plus its bundled dependencies)
DEPLOY_FILES = $(DLL_NAME) ECommons.dll $(PROJECT_NAME).deps.json automarketlogo_icon_64.png

# Rebuild when any source file changes, not just the entry point
SOURCES := $(shell find . -name '*.cs' -not -path './bin/*' -not -path './obj/*') $(CSPROJ) $(SOURCE_JSON)

# .NET build configuration
CONFIGURATION = Debug

.PHONY: all build build-only clean deploy rebuild info package package-dev help

# Default target
all: build

# Build and deploy the plugin
build: $(BUILD_DLL) deploy
	@echo "✅ Build and deployment complete!"
	@echo "   DLL: $(BUILD_DLL)"
	@echo "   Installed to: $(PLUGIN_DIR)"

# Build the DLL
$(BUILD_DLL): $(SOURCES)
	@echo "🔨 Building $(PROJECT_NAME)..."
	dotnet build -c $(CONFIGURATION)
	@test -f $(BUILD_DLL) || (echo "❌ Build failed - DLL not found" && exit 1)

# Copy JSON to build output (if it doesn't exist)
$(BUILD_JSON): $(SOURCE_JSON)
	@cp $(SOURCE_JSON) $(BUILD_JSON)

# Deploy files to plugin directory (requires build first)
deploy: $(BUILD_DLL)
	@echo "📦 Deploying plugin files to $(PLUGIN_DIR)..."
	@mkdir -p "$(PLUGIN_DIR)"
	@for f in $(DEPLOY_FILES); do \
		if [ -f "$(BUILD_DIR)/$$f" ]; then \
			cp "$(BUILD_DIR)/$$f" "$(PLUGIN_DIR)/$$f" && echo "   ✅ Copied $$f"; \
		else \
			echo "   ⚠️  $$f not found in $(BUILD_DIR)"; \
		fi; \
	done
	@cp $(SOURCE_JSON) "$(PLUGIN_DIR)/$(JSON_NAME)" && echo "   ✅ Copied $(JSON_NAME)"

# Clean build artifacts
clean:
	@echo "🧹 Cleaning build artifacts..."
	dotnet clean
	@echo "✅ Clean complete"

# Rebuild from scratch
rebuild: clean build

# Just build without deploying
build-only:
	@echo "🔨 Building only (no deployment)..."
	dotnet build -c $(CONFIGURATION)

# Show plugin files info
info:
	@echo "Plugin Information:"
	@echo "  Project: $(PROJECT_NAME)"
	@echo "  Build DLL: $(BUILD_DLL)"
	@echo "  Plugin Directory: $(PLUGIN_DIR)"
	@echo ""
	@if [ -f $(BUILD_DLL) ]; then \
		ls -lh $(BUILD_DLL); \
	else \
		echo "  ❌ DLL not built yet. Run 'make build' first."; \
	fi
	@if [ -d "$(PLUGIN_DIR)" ]; then \
		echo ""; \
		echo "Installed files:"; \
		ls -lh "$(PLUGIN_DIR)"/$(PROJECT_NAME).* 2>/dev/null || echo "  No files installed"; \
	fi

# Package plugin for release
# Usage: make package RELEASE_TAG=v1.4.2
#   1. Sets AssemblyVersion 1.4.2.0 in AutomarketPro.json, AutomarketPro.yaml and repo.json
#      (plus repo.json download links and LastUpdate) via scripts/set-version.sh
#   2. Builds a Release binary stamped with that version
#   3. Zips it to dist/AutomarketPro.zip
RELEASE_DIR = bin/Release

package:
	@if [ -z "$(RELEASE_TAG)" ]; then \
		echo "❌ RELEASE_TAG is required, e.g. make package RELEASE_TAG=v1.4.2"; exit 1; \
	fi
	@if git rev-parse -q --verify "refs/tags/$(RELEASE_TAG)" >/dev/null; then \
		echo "❌ Tag $(RELEASE_TAG) already exists - pick a new version"; exit 1; \
	fi
	@./scripts/set-version.sh $(RELEASE_TAG)
	@echo "🔨 Building Release..."
	dotnet build -c Release
	@echo "📦 Creating release package..."
	@mkdir -p dist
	@rm -f dist/$(PROJECT_NAME).zip
	@cd $(RELEASE_DIR) && \
		([ -f $(DLL_NAME) ] && zip -q ../../dist/$(PROJECT_NAME).zip $(DLL_NAME) || (echo "❌ $(DLL_NAME) not found" && exit 1)) && \
		([ -f ECommons.dll ] && zip -q ../../dist/$(PROJECT_NAME).zip ECommons.dll || (echo "❌ ECommons.dll not found - plugin would fail to load" && exit 1)) && \
		([ -f $(DLL_NAME:.dll=.deps.json) ] && zip -q ../../dist/$(PROJECT_NAME).zip $(DLL_NAME:.dll=.deps.json) || echo "⚠️  $(DLL_NAME:.dll=.deps.json) not found") && \
		cd ../.. && \
		([ -f $(JSON_NAME) ] && zip -q dist/$(PROJECT_NAME).zip $(JSON_NAME) || (echo "❌ $(JSON_NAME) not found" && exit 1)) && \
		([ -f $(PROJECT_NAME).yaml ] && zip -q dist/$(PROJECT_NAME).zip $(PROJECT_NAME).yaml || true)
	@if [ -f dist/$(PROJECT_NAME).zip ]; then \
		echo "✅ Package created: dist/$(PROJECT_NAME).zip"; \
		ls -lh dist/$(PROJECT_NAME).zip; \
		echo ""; \
		echo "Package contents:"; \
		unzip -l dist/$(PROJECT_NAME).zip | grep -E "\.(dll|json|yaml)$$" || echo "  (checking contents...)"; \
	else \
		echo "❌ Package creation failed"; \
		exit 1; \
	fi

# Package plugin for dev installation
package-dev: $(BUILD_DLL) $(BUILD_JSON)
	@echo "📦 Creating dev package..."
	@mkdir -p dist
	@rm -f dist/$(PROJECT_NAME)-dev.zip
	@cd $(BUILD_DIR) && \
		([ -f $(DLL_NAME) ] && zip -q ../../dist/$(PROJECT_NAME)-dev.zip $(DLL_NAME) || (echo "❌ $(DLL_NAME) not found" && exit 1)) && \
		([ -f ECommons.dll ] && zip -q ../../dist/$(PROJECT_NAME)-dev.zip ECommons.dll || echo "⚠️  ECommons.dll not found - may cause loading issues") && \
		([ -f $(DLL_NAME:.dll=.deps.json) ] && zip -q ../../dist/$(PROJECT_NAME)-dev.zip $(DLL_NAME:.dll=.deps.json) || echo "⚠️  $(DLL_NAME:.dll=.deps.json) not found") && \
		cd ../.. && \
		([ -f $(JSON_NAME) ] && zip -q dist/$(PROJECT_NAME)-dev.zip $(JSON_NAME) || (echo "❌ $(JSON_NAME) not found" && exit 1)) && \
		([ -f $(PROJECT_NAME).yaml ] && zip -q dist/$(PROJECT_NAME)-dev.zip $(PROJECT_NAME).yaml || true)
	@if [ -f dist/$(PROJECT_NAME)-dev.zip ]; then \
		echo "✅ Dev package created: dist/$(PROJECT_NAME)-dev.zip"; \
		ls -lh dist/$(PROJECT_NAME)-dev.zip; \
		echo ""; \
		echo "Package contents:"; \
		unzip -l dist/$(PROJECT_NAME)-dev.zip | grep -E "\.(dll|json|yaml)$$" || echo "  (checking contents...)"; \
	else \
		echo "❌ Package creation failed"; \
		exit 1; \
	fi

# Help message
help:
	@echo "AutomarketPro Plugin Makefile"
	@echo ""
	@echo "Available targets:"
	@echo "  make build      - Build and deploy plugin (default)"
	@echo "  make build-only - Build without deploying"
	@echo "  make deploy     - Deploy files (after building)"
	@echo "  make package RELEASE_TAG=vX.Y.Z - Set version everywhere, build Release, create zip"
	@echo "  make package-dev - Create dev zip package"
	@echo "  make clean      - Clean build artifacts"
	@echo "  make rebuild    - Clean and rebuild"
	@echo "  make info       - Show plugin file information"
	@echo "  make help       - Show this help message"
	@echo ""
	@echo "Plugin will be installed to:"
	@echo "  $(PLUGIN_DIR)"
	@echo "  (override with PLUGIN_DIR=..., Dalamud libs with DALAMUD_HOME=...)"

