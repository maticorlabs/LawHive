# LawHive: local, multi-agent legal document intelligence

LawHive reads a client's documents (digital PDFs, scanned and decades-old paper, faxes, phone photos, Word files, Outlook/EML emails), extracts **verified** facts, builds the chronology, answers questions and drafts legal documents. **Every statement cites its source page**, and gaps are marked `[[MISSING: …]]` instead of being guessed.

Everything runs **locally**: C#/.NET 10 microservices, Tesseract OCR and Ollama models. Gemini, Grok and OpenAI are optional, opt-in fallbacks. Confidential material never leaves the machine unless you enable a cloud provider.

```mermaid
flowchart LR
    UI[Web UI] --> GW[Gateway :5000<br/>YARP reverse proxy]
    GW --> DOC[Documents :5101<br/>cases · files · pipeline · drafts]
    GW --> AG[Agents :5104<br/>multi-agent orchestrator]
    GW --> IDX[Index :5103<br/>hybrid RAG search]
    GW --> EX[Extraction :5102<br/>text + OCR]
    DOC -- 1 extract --> EX
    DOC -- 2 index --> IDX
    DOC -- 3 intake --> AG
    AG -- retrieve --> IDX
    AG -- facts / save draft --> DOC
    EX -. vision OCR .-> OL[(Ollama)]
    IDX -. embeddings .-> OL
    AG -. LLM .-> OL
    AG -. optional fallback .-> CL[(Gemini / Grok / OpenAI)]
```

## Services

| Service | Port | Responsibility |
|---|---|---|
| `LawHive.Gateway` | 5000 | Login (OIDC or dev fallback), YARP reverse proxy that mints per-request service tokens, web UI, aggregated `/api/system/health` |
| `LawHive.Documents.Api` | 5101 | Cases and per-case membership, uploads (SHA-256 de-dup, AES-GCM encrypted at rest), background pipeline, facts, drafts, Word export, audit log. EF Core + SQLite |
| `LawHive.Extraction.Api` | 5102 | Format detection, native text, tiered OCR, email + attachment recursion, content-hash cache |
| `LawHive.Index.Api` | 5103 | Page-exact legal chunking, Ollama embeddings, BM25 + vector hybrid search. SQLite |
| `LawHive.Agents.Api` | 5104 | Agent team + deterministic verifiers |

Shared building blocks: `LawHive.Contracts` (DTOs), `LawHive.Llm` (provider abstraction and router), `LawHive.ServiceDefaults` (health, ProblemDetails, OpenAPI/Scalar at `/scalar`, correlation IDs, Polly resilience).

## How precision is enforced

1. **Text extraction picks the best source per page.** A trustworthy PDF text layer is read natively (exact). A scanned or garbled page is rendered by PDFium at 300 DPI and OCR'd by **Tesseract 5 LSTM**. Before OCR, Leptonica converts to greyscale, upscales low-res faxes and deskews. Faded or stained paper gets a **Sauvola binarisation** retry. Pages still below 65% confidence are re-transcribed by a **local vision LLM** (`qwen2.5vl`), which is told to mark `[illegible]` rather than guess. Pages below 80% are flagged "verify manually" in the UI. Archaic glyphs (ſ, ligatures) and line-break hyphenation are normalised; spelling is never "corrected".
2. **Facts come from 2 extractors.** A deterministic **rule extractor** finds dates (including "the 5th day of March, A.D. 1923"), money (₹/Rs. lakh/crore, $, £, €), case numbers and citations (US dockets, UK neutral, AIR/SCC, U.S. Reports), statutes and contacts. An **LLM fact agent** adds parties/roles, obligations, deadlines, claims and events. Each LLM fact must quote verbatim evidence.
3. **A grounding verifier rejects hallucinations.** The quoted evidence must actually appear on the page (≥80% word coverage, which tolerates OCR noise). Every number in the value must appear in that evidence, and wrong page numbers are corrected.
4. **Retrieval is hybrid.** BM25 keeps identifiers like `2:23-cv-01234` or `Rs. 1,35,000` exact, and the vectors catch paraphrases. The 2 are fused by reciprocal-rank fusion, with boosts for exact identifiers and quoted phrases. A planner agent issues several targeted queries per task.
5. **A citation verifier checks generated output.** Every sentence an agent writes must cite `[S#]` (a source excerpt) or `[F#]` (a verified fact). In the UI, every citation chip opens the exact excerpt or fact evidence, with document and page. The verifier checks that cited sources exist, that every number and date appears in the cited text (dates are compared after normalisation), and that names match. It also flags factual sentences with no citation. A **clause check** confirms that "clause N" exists and that its text actually concerns the sentence. Placeholders that wrap a value already in the documents are flagged. A draft with high-severity problems goes back to the drafter for a repair round, and the lawyer sees the grounding score and each issue.
6. **Generated text is cleaned deterministically.** Lines a model looped on are removed. When a model states correct facts but omits tags (common with small models), a **citation linker** attaches the citation, but only to a source (or pair) that contains every number, date and name in the sentence. Unsupported sentences stay uncited and flagged. The linker's work is listed in the agent trace.
7. **Letter headers are never model-guessed.** Date, recipient, address and reference are built from verified facts. The recipient is the opposing party, or the client for advice letters. An address is used only when the evidence attaches it directly to that person ("Vikram Singh, residing at …"). Anything uncertain becomes `[[MISSING: …]]`.

## Agent team (`LawHive.Agents.Api`)

| Agent | Tier | Job |
|---|---|---|
| RuleExtractor | deterministic | Dates, amounts, case numbers, statutes, contacts with evidence |
| Classifier | Fast | Document type, date, parties, factual summary |
| FactExtractor | Fast | Semantic facts, page-batched and run in parallel |
| GroundingVerifier | deterministic | Evidence and number check, page re-anchoring |
| Researcher | Fast | Query planning, parallel hybrid search, RRF fusion |
| CaseAnalyst | Reasoning | Cited summary, issues, strengths, risks, missing info |
| Answerer | Reasoning | Q&A strictly from documents |
| Drafter | Reasoning | 8 templates (demand letter, legal notice, client advice, chronology, contract review, pleading outline, case memo, reply email) plus revision |
| CitationVerifier | deterministic | Grounding score and issues for every generated text |
| TimelineBuilder | deterministic | Chronology from verified dated facts |

## Getting started (Windows)

Prerequisites: .NET 10 SDK, [Ollama](https://ollama.com).

```powershell
./scripts/setup-models.ps1          # downloads eng.traineddata (tessdata_best) + pulls qwen2.5:3b, nomic-embed-text, qwen2.5vl:7b
./scripts/run-all.ps1               # builds and starts all 5 services
start http://localhost:5000          # sign in as alice / alice-dev-password (or bob / bob-dev-password)
./scripts/stop-all.ps1
```

`run-all.ps1` runs the services in the `Development` environment, which turns on the gateway's local dev login (users in
`src/Services/LawHive.Gateway/appsettings.Development.json`). It also generates the shared service signing key once, in
`data/service-auth.key`. For real use, configure OIDC and run with `-Environment Production` (see *Production hardening*).

Sample (fictional) documents to try are in `samples/`.

Without `tessdata`, digital documents work fully, and scanned pages fall back to the vision model (or are reported as unreadable). The status pill in the UI shows what is missing.

## Performance and hardware

Deterministic work is fast on any machine: native text, rule extraction, BM25 search and verification take milliseconds, and Tesseract takes a few seconds per page. LLM speed depends entirely on hardware:

| Hardware | `qwen2.5:3b` intake per short document | Notes |
|---|---|---|
| 2-core laptop CPU, no GPU (the dev machine) | ~3–5 min | measured; keep `MaxConcurrentRequests: 1` so calls don't split the cores |
| 8-core desktop CPU | ~30–60 s | estimate |
| Consumer NVIDIA GPU (8 GB+) | a few seconds | estimate; also allows a 14B–32B `ReasoningModel` for stronger drafting |

**Model size matters for drafting.** In end-to-end runs, `qwen2.5:3b` classified documents and extracted facts well (every LLM fact passed the grounding check). Its drafts, however, mixed up parties and clauses. The verifiers flag this, but the output still needs heavy editing. For analysis and drafting, set `ReasoningModel` to a 14B+ model (e.g. the installed `qwen3.8:27b`) on a GPU, or use an opt-in cloud provider. Keep the 3B model on the Fast tier.

For fast results on weak hardware without a GPU, set `Llm:Primary` to `Gemini` or `Grok` (with an API key). This sends document text to that provider, so only do it where client confidentiality permits.

## Configuration

Each service has its own `appsettings.json`; any key can be overridden by environment variable (e.g. `Llm__Ollama__ReasoningModel`).

| Setting | Where | Default |
|---|---|---|
| `Llm:Ollama:FastModel` / `ReasoningModel` | Agents | `qwen2.5:3b` / `qwen2.5:3b`. On a GPU, set `ReasoningModel` to a larger model (e.g. your installed `qwen3.8:27b`) for better analysis and drafting |
| `Llm:Ollama:VisionModel` | Extraction | `qwen2.5vl:7b` |
| `Llm:Ollama:EmbeddingModel` | Index | `nomic-embed-text` (changing it ignores old vectors; re-process documents) |
| `Llm:Gemini/Grok/OpenAI:Enabled` + `ApiKey` | Agents, Extraction | `false`. Opt-in cloud fallback |
| `Extraction:Languages` | Extraction | `eng` (e.g. `eng+hin+fra`, download each with `setup-models.ps1 -Languages`) |
| `Extraction:VisionFallbackThreshold` | Extraction | `0.65` |
| `Extraction:AllowCloudVision` | Extraction | `false` |
| `Agents:DateOrder` | Agents | `DMY` (use `MDY` for US documents) |
| `Agents:MaxRepairRounds` | Agents | `1` |

| `ServiceAuth:SigningKey` | all services + gateway | **required**, same value everywhere (≥ 32 bytes; `run-all.ps1` generates one) |
| `Authentication:Oidc:Authority` / `ClientId` / `ClientSecret` | Gateway | empty. Setting `Authority` switches login to OIDC |
| `Authentication:DevLogin:Enabled` / `Users` | Gateway | `false` (on in `appsettings.Development.json`). Ignored when OIDC is configured |
| `Documents:Encryption:Key` | Documents | empty: a random key is generated into `Documents:Encryption:KeyFile` (`data/keys/storage.key`), protected with DPAPI |
| `Documents:Security:LegacyCaseOwner` | Documents | empty. User id (e.g. `dev:alice`) that takes ownership of cases created before access control existed |

Keep API keys out of source: `dotnet user-secrets` or environment variables (`Llm__Gemini__ApiKey`, `ServiceAuth__SigningKey`, `Documents__Encryption__Key`).

## API (via gateway)

All `/api` calls need a signed-in session (the browser gets `401` and the UI redirects to `/auth/login`). State-changing calls
also need the `X-LawHive-Request: 1` header, which the web UI sends. A case and everything in it (documents, text, files, facts,
drafts) is visible only to that case's members; anyone else gets `404`.

| Method | Path | |
|---|---|---|
| GET | `/auth/login`, `/auth/me` · POST `/auth/logout` | sign in (OIDC redirect or dev form), current user, sign out |
| POST/GET | `/api/cases` | create a case (you become its owner) / list your cases |
| GET · PUT · DELETE | `/api/cases/{id}/members`, `/api/cases/{id}/members/{userId}` `{ "role": "Member" \| "Owner" }` | list members (members) · add or change a member, remove anyone (owners) · leave the case (members) |
| GET | `/api/cases/{id}/audit?take=200` | audit trail of the case (owners) |
| POST | `/api/cases/{id}/documents?forceOcr=` | multipart upload (`files`), processed in background |
| GET | `/api/cases/{id}/documents`, `/api/documents/{id}`, `/api/documents/{id}/text`, `/api/documents/{id}/file` | status, per-page text with engine and confidence, original |
| POST | `/api/documents/{id}/reprocess?forceOcr=true` | re-run the pipeline |
| GET | `/api/cases/{id}/facts` | verified facts with verbatim evidence and page |
| POST | `/api/agents/analyze` · `/api/agents/ask` · `/api/agents/draft` | multi-agent analysis, Q&A, drafting |
| GET | `/api/agents/templates` | draft types |
| GET/PUT/DELETE | `/api/drafts/{id}`, GET `/api/drafts/{id}/docx?clean=true` | edit and export to Word |
| POST | `/api/extract` | direct text extraction (stateless) |

The index is no longer reachable through the gateway: its search would bypass per-case access control, so only backend
services may call it (Agents checks case access through Documents first).

Each service also exposes `/health`, `/alive`, `/openapi/v1.json` and `/scalar`.

## Tests

```powershell
dotnet test LawHive.slnx
```

222 tests: unit tests for normalisation, format detection, OCR tiering, chunking, BM25/RRF, date and amount parsing, grounding and citation verification, and provider request formats. They also include orchestrator flows with a scripted LLM, real PDFium rendering, and in-process API integration tests (`WebApplicationFactory`) for the Extraction, Index, Documents and Gateway services. Security
tests cover token forgery, tampering and expiry, rejection of unauthenticated calls, gateway login, cookie stripping and CSRF,
per-case access control for every Documents endpoint, the audit trail, and encryption round-trips, including tamper detection and
migration of legacy plaintext files. One extra test runs real Tesseract OCR on a rendered page; it is skipped until `tessdata` is installed.

## Production hardening

What is in place:

- **Login at the gateway.** Cookie sessions (`HttpOnly`, `SameSite=Lax`, 8 h sliding). With `Authentication:Oidc:Authority` set,
  sign-in uses OpenID Connect (authorization code + PKCE; e.g. Entra ID, Okta, Keycloak). Otherwise a development-only
  username/password form is used, and only when `Authentication:DevLogin:Enabled` is set. The gateway refuses to start with
  neither. Unauthenticated page loads are redirected to sign-in and API calls get `401`. State-changing API calls must carry
  `X-LawHive-Request` (CSRF defence). Post-login redirects are local-only.
- **Service-to-service trust.** The gateway never forwards the session cookie or a client `Authorization` header. For each
  proxied request it mints a 5-minute HS256 JWT (`iss=lawhive`, `aud=lawhive-services`) naming the user (`sub`, `name`, `email`)
  and the calling service (`svc`). Every backend validates it (`LawHive.ServiceDefaults/ServiceAuth.cs`: pinned algorithm,
  constant-time signature check, expiry). Every endpoint except `/health` and `/alive` rejects calls without a valid token.
  Service clients mint their own token per call, carrying the user when acting for one. Index endpoints and Agents `/intake` only
  accept other backend services (`svc` ≠ `gateway`).
- **Per-case access control** (`LawHive.Documents.Api/Security`). The creator of a case is its owner. Owners add or remove
  members and other owners, read the audit trail and delete the case. Members work with documents, facts and drafts and may
  leave the case. A case always keeps at least one owner. Non-members get `404` (so case ids cannot be probed), including when
  Agents asks on their behalf. To keep cases created before this change accessible, set `Documents:Security:LegacyCaseOwner`;
  until then they are inaccessible.
- **Encryption at rest of original files.** AES-256-GCM, with a random nonce per file and the storage path bound as associated
  data. The key comes from `Documents:Encryption:Key` (inject it from a secret store), or on Windows is generated into a
  DPAPI-protected key file (`data/keys/storage.key`, current user). **Back that file up, and run the service as the same Windows
  user.** Without it, originals cannot be decrypted. Plaintext files from earlier versions are encrypted at startup.
- **Audit log.** An append-only `AuditLog` table, kept after a case is deleted, plus the `LawHive.Audit` log category. It records
  case create/view/delete, uploads, document text views, downloads, reprocessing, deletions, facts views (including by Agents for
  a user), draft save/view/edit/export/delete, membership changes, audit reads, and denied access attempts. Each entry has the
  user, the calling service, the correlation id and the client IP.

Still to do before handling real client data:

- Encrypt the SQLite databases (`documents.db` holds extracted text, facts and drafts; the index holds chunks and embeddings),
  e.g. with SQLCipher or BitLocker/EFS on the data volume.
- TLS between all hops, and bind backends to a private network. The shared HMAC key means any service holding it can act as
  any user: rotate it, keep it in a secret store, or move to asymmetric keys or mTLS per service.
- Map IdP groups/roles (e.g. firm admins) and look users up by email when adding members. Today members are added by user id
  (`sub`), and there is no UI for membership or the audit trail yet (API only).
- Ship audit events to tamper-evident storage (WORM / SIEM) and set retention.
- Durable queue (e.g. RabbitMQ) instead of the in-process channel if services are scaled out; Postgres + pgvector or Qdrant for large corpora.
- Containerisation (Tesseract native libraries need per-OS packaging) and OpenTelemetry tracing.
- Legacy `.doc`/`.xls` input (convert to PDF/DOCX first).
