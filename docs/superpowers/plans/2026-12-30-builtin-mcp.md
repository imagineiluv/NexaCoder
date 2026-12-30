# Built-in MCP Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans.

**Goal:** Zero required config for trusted local SVN, PLC, SECS MCP.
**Architecture:** Shared BuiltInMcpRegistry calls the existing SimulatorServers registration, adds SVN for a valid opened working-copy root, then uses the existing manager, cards, and tool routing.
**Tech Stack:** C# 9, .NET Framework 4.8, existing stdio, xUnit.
**Spec:** docs/superpowers/specs/2026-12-30-builtin-mcp-design.md

## Global Constraints
No Node/network service/new NuGet, no remote SVN history without manual opt-in, no arbitrary repo executables, no broadened project root; existing config wins.

## Review Focus
Missing trusted svn.exe, junction/unsafe paths, repo-provided path, duplicate explicit server, deny precedence, stale project context.

## Tasks
- [ ] Extend SimulatorServersTests with registry tests for a fake local WC, approved explicit executable, absent CLI/dependency, non-SVN, duplicates, deny and repo config restrictions; build/run RED.
- [ ] Add BuiltInMcpRegistry.AddTo(config, root, appFolder), SVN options, trusted path discovery and scope restriction, shared CLI/WPF entry, retain cards and guarded calls.
- [ ] Run targeted MCP tests and synthetic SVN file:// diagnostic through built CLI without mcpServers config, then full Windows tests. Document config/limitations, commit and push isolated branch only if verification supports it.

Verification so far: RED test failed on missing registry, native Windows CLI/WPF build succeeded; 54 targeted MCP tests and 28 actual local SVN smoke checks passed. Full suite 3516/3517 on final candidate (screen interaction timing failure); earlier full 3513/3514 (HTTP mock initialization timeout). Both isolated reruns passed (2/2). Do not merge until full verification resolves these failures.
