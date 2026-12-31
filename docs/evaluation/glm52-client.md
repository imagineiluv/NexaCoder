# GLM 5.2: closed-network client configuration and acceptance

This patch changes NexaCoder only. It does not change the model, server settings or policy, and includes no endpoint or credentials from the owner.

## Safe starting configuration

Put these values in the existing local `nexacoder.yaml` (or the equivalent JSON) using the exact model ID and endpoint already authorized by your organization. Do not replace its URL or authentication settings with a public service.

```yaml
llm:
  model: zai-org/GLM-5.2  # replace with the exact ID from your approved server
  contextWindow: 32768   # example only; use the verified server limit
  toolMode: native       # use text only if toolcheck recommends it
agent:
  profile: auto
  thinking: adaptive     # opt in to less reasoning after ordinary successful tool steps
  modelProfiles:
    '*glm-5.2*': full    # the default is already full; optional explicit mapping
autoApprove: false
```

GLM 5.2 model names and quantized forms automatically select the model maker's
sampling defaults (temperature 1.0, top-p 0.95). All existing explicit sampling
values, including null, override defaults. The 32K context gets the existing
8K thinking-model output reservation, bounded by `maxOutputTokens`; the server's
actual context is not inferred from the model's advertised 1M context.

The vendor's model card, [generation_config.json](https://huggingface.co/zai-org/GLM-5.2/blob/main/generation_config.json)
and [chat template](https://huggingface.co/zai-org/GLM-5.2/blob/main/chat_template.jinja)
describe different behavior from GLM 5.3. The [vLLM serving recipe](https://recipes.vllm.ai/zai-org/GLM-5.2)
and [SGLang serving recipe](https://docs.sglang.io/cookbook/autoregressive/GLM/GLM-5.2)
document High (lower effort) and Max (default). Low/medium are not separate
levels in the published 5.2 template.

Ordinary steps leave effort to the server by default. The existing agent's
less-thinking steps request High through `chat_template_kwargs.reasoning_effort`
rather than disabling thinking or passing Low. If the server explicitly rejects
this optional field, the request is retried without the adaptation and this
client remembers the refusal. Configured `llm.reasoningEffort`, raw effort or
enable_thinking fields override automatic adaptation. Leave them unset for
adaptive behavior; pin them only after verifying that your endpoint supports it.
In particular, a successful HTTP response cannot prove the server applied
the requested effort.

Reasoning is not replayed by default for GLM 5.2, since the owner's backend
has not been qualified. If `llm.sendReasoning: true` is explicitly enabled,
only the current turn is replayed as `reasoning_content`, not every prior
turn. No new model call is made to detect capabilities automatically.

## Qualification on the approved local endpoint

1. `nexacoder --config <local-config-path> ping`: confirm model ID, context
   and effective sampling/profile. Check streaming response and reported usage.
2. `nexacoder --config <local-config-path> toolcheck`: synthetic read probe;
   exactly one complete read call with the intended path and valid JSON, then
   a returned random title after sending the synthetic result. It performs no
   disk file reads or real tool action; a malformed or incorrect roundtrip fails.
   It accepts native structured or recognized text/XML calls.
3. Only after the above, use `nexacoder eval` on synthetic, non-customer C# and
   TestBench fixtures. Use the same deployed model, context, task fixtures,
   seed/limits, and all other settings in both arms. Compare old main vs this
   branch first; then compare `agent.thinking: always` vs `adaptive` without
   changing the model server.
4. Report task pass counts, complete/partial/failed replies, independent
   deterministic verification status, total actual prompt/completion tokens
   from all reported usage frames (unknown when absent), elapsed and first
   token latency, tool-call failures, retries, and timeouts. An answer returned
   is not a task pass. Include negative cases, such as a schema-valid SECS
   result with sender/receiver reversed, that deterministic tests must reject.
5. Do not infer model accuracy or token savings from native unit tests or
   the synthetic mock SSE capability checks. Preserve the existing policy and
   use a separate validated branch; do not silently switch models or relax
   permission rules.

Mock-based tests exercise known model identifiers, original 5.3 behavior,
sampling override, current-turn reasoning opt-in, adaptive-response refusal,
and native and text/XML streamed tool roundtrips. They are independent of
the deployed model. Real GLM 5.2 A/B and real closed-network endpoint
qualification remain pending.
