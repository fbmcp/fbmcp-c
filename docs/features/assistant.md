# Assistant Prompts and Feedback

`fbmcp-c` stores installation-specific instructions for the AI assistant (`fbmcp-assist`) per dashboard vertical and collects user ratings on assistant responses (`src/Fbmcp.Api.Core/Assistant/`, `src/Fbmcp.Api/Operator/AssistantEndpoints.cs`).

## Assistant Prompts

Implemented in `AssistantPromptService` and stored in `assistant_prompts`:

- Keyed by `preset` (vertical name, max 16 chars) with `instructions` (max 2,000 chars), `starters` (jsonb list of suggested starter questions), `updated_by`, and `version` concurrency token.
- `fbmcp-assist` reads these prompts to customize system instructions and starter suggestions per vertical.

## Assistant Feedback

Implemented in `AssistantFeedbackService` and stored in `assistant_feedback`:

- Records thumbs-up/down ratings (`rating`, `preset`, `model`, `question` max 2,000 chars, `answer` max 4,000 chars, `comment` max 1,000 chars, `user_id`, `user_name`, `created_at`).
- Any signed-in user can submit feedback; only admins can list collected feedback to refine prompts.

## Assistant Usage

Implemented in `AssistantUsageService` and stored in `assistant_usage`, one row per UTC day, user and model:

- Counts questions, input tokens and output tokens, never questions or answers. Days older than 90 are deleted when an answer begins.
- Before each answer `fbmcp-assist` sets tokens aside in `assistant_reservations`. The answer may begin while neither the user's UTC day nor the installation's UTC month is used up, with everything set aside counted as used. Reservations wait for each other (an advisory lock), so many answers at once, from any copy of `fbmcp-assist`, cannot all take the last tokens.
- Settling replaces the reservation by what the answer used, once however often it is sent. A reservation that is never settled stays counted.
- The month's budget is one row in `assistant_budget`. Until an admin changes it, it is 50,000,000 tokens. It is always a number: 0 pauses every answer, and there is no unlimited setting. Changes are recorded in the activity log.
- `src/Fbmcp.Api/Internal/AssistantUsageEndpoints.cs` serves `fbmcp-assist`, `fbmcp-crud-real-estate` and `fbmcp-messages`, by their certificates.

| Method | Path | Description |
| --- | --- | --- |
| `POST` | `/internal/v1/assistant-usage/reservations` | Sets `tokens` aside for one answer (`userId`, `userName`, `model`, `dailyTokens`). Returns `id`, or `reached` (`day` or `month`) without an `id`, and `userToday`. |
| `POST` | `/internal/v1/assistant-usage/reservations/{id}/settle` | Replaces it by `inputTokens` and `outputTokens`. `404` when it is unknown or already settled. |
| `GET` | `/internal/v1/assistant-usage?days=30` | Returns the rows of the last `1..90` days, newest first. |

## Endpoints

| Method | Path | Permission | Description |
| --- | --- | --- | --- |
| `GET` | `/api/v1/assistant/prompts` | `data.read` | Lists assistant prompt configurations for all verticals. |
| `GET` | `/api/v1/assistant/prompts/{preset}` | `data.read` | Returns the assistant prompt and `ETag` for one vertical. |
| `PUT` | `/api/v1/assistant/prompts/{preset}` | `ai.manage` | Updates a vertical's instructions and starter prompts (`412` on `If-Match` mismatch). |
| `GET` | `/api/v1/assistant/budget` | `ai.manage` | Returns the month's budget, the used tokens and the reserved part of them. |
| `PUT` | `/api/v1/assistant/budget` | `ai.manage` | Changes the month's budget (`monthlyTokens`, 0 to 1,000,000,000,000). |
| `POST` | `/api/v1/assistant/feedback` | `own.manage` | Submits a thumbs-up or thumbs-down rating on an assistant answer. |
| `GET` | `/api/v1/assistant/feedback` | `ai.manage` | Lists submitted assistant feedback ordered by time. |
