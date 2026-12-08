# Support Triage Assistant

A .NET 10 console prototype that evaluates two ways to triage support tickets. Each prediction includes a category, urgency, summary, and next step for a human reviewer. The app reads fictional tickets from a bundled dataset and does not open, assign, or close real tickets.

## Run offline

From this directory:

```powershell
dotnet run -- --self-test
dotnet run -- --baseline
```

The offline checks cover valid structured responses, refusals, unsupported labels, and rule ordering. The baseline uses fixed keywords. It correctly classified **16/20 categories (80%)**, **19/20 urgency labels (95%)**, and **15/20 tickets on both labels (75%)**.

- **T08:** A duplicate charge blocked several shipments. The baseline routed it to billing but missed the urgency because the wording did not match its escalation rules.
- **T19:** A training guide happened to mention “invoice.” The baseline routed the request to billing even though the user asked for an image change.

These cases are useful for a demo of why routing can benefit from context and where a person should review a suggestion.

## Compare with an LLM

Set `OPENAI_API_KEY` in your local environment and set `OPENAI_MODEL` to a model available to your account that supports structured outputs. Then run:

```powershell
dotnet run -- --live
```

Live mode makes up to 20 billable [Responses API](https://developers.openai.com/api/reference/responses/overview) calls. It submits only the fictional ticket text and requests [structured outputs](https://developers.openai.com/api/docs/guides/structured-outputs?api-mode=responses). Expected labels remain local. Offline commands need neither API access nor credentials.

Compare category accuracy, urgency accuracy, exact matches, API failures, and skipped cases. The evaluator prints mismatches for review. Run the same cases against both methods, then add a separate labeled set before drawing conclusions about how well either method generalizes.

Live LLM results are pending. The figures above come from the local keyword baseline.
