# Swarmer V4 Proposal Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox syntax for tracking.

**Goal:** Generate and review a bounded proposal without any automatic execution.
**Architecture:** Core typed parser and registry; Server coordinator adapter with existing no-tools OpenAiChatClient and bounded transport; existing review/save/run boundaries remain.
**Tech Stack:** C# .NET Framework 4.8, System.Text.Json, existing NexaCoder.Core/HttpClient.
**Spec:** docs/superpowers/specs/2027-01-02-swarmer-v4-proposals-design.md

## Global Constraints
No remote/persistent agent changes, real model requests, actual job creation, or paths in the prompt. Maximum 32 nodes, 128 dependencies, 16 ephemeral records, 120 seconds and one active generation.

## Review Focus
- Unknown or duplicate JSON members, cycles, mismatched/disabled project, cross-repository integrated dependency: reject.
- Cancellation/config edit races and late output must not become ready.
- No raw prompts/model responses/secrets in API errors or logs.
- Byte/media limits, explicit stop finish, no tool calls.
- Status polling and save revision checks must not bypass review or mutate queue.

## Tasks
1. [x] RED unit tests for strict graph parser and cancellation/sealed state; add contracts and registry, GREEN focused suite.
2. [x] Coordinator captures and revalidates allowlist/pins; implement no-tool structured planner call with transport caps and bounded timeout, typed API.
3. [x] Existing save checks expectedConfigRevision and accepts optional field; verify stale proposal and malformed response.
4. [x] Build native Framework 4.8 and run local synthetic server test, no actual model; verify result draft and cancellation/timeout behavior.
5. [ ] Integrate and run final gates under root coordination.

Local verification: 11/11 focused native core tests, native Server build successful, 17/17 isolated HTTP synthetic smoke assertions. No real model, deployment or integrated V4 claim.
