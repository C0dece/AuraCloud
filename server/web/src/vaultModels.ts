export type SecretKind = "password" | "pin" | "token" | "key" | "note";
export type ServiceKind = "web" | "desktop" | "both";

export interface VaultFolder {
  id: string;
  name: string;
  updatedUtc: string;
}

export interface VaultCustomField {
  id: string;
  name: string;
  value: string;
  isHidden: boolean;
}

export interface SecretHistoryEntry {
  password: string;
  changedUtc: string;
  note?: string;
}

export interface SecretContainer {
  id: string;
  name: string;
  kind: SecretKind;
  password: string;
  totpSecret: string;
  notes: string;
  customFields: VaultCustomField[];
  tags: string[];
  passwordUpdatedUtc: string;
  history: SecretHistoryEntry[];
  createdUtc: string;
  updatedUtc: string;
}

export interface ServiceBinding {
  id: string;
  containerId: string;
  title: string;
  kind: ServiceKind;
  urls: string[];
  appProcessNames: string[];
  windowTitlePatterns: string[];
  username: string;
  totpSecretOverride: string;
  autoTypeSequence: string;
  folderId: string;
  favorite: boolean;
  tags: string[];
  notes: string;
  lastUsedUtc?: string;
  createdUtc: string;
  updatedUtc: string;
}

export interface VaultCardEntry {
  id: string;
  label: string;
  cardholderName: string;
  cardNumber: string;
  expMonth: number;
  expYear: number;
  brand: string;
  notes: string;
  updatedUtc: string;
}

export interface VaultAddressEntry {
  id: string;
  label: string;
  fullName: string;
  email: string;
  phone: string;
  country: string;
  city: string;
  postalCode: string;
  addressLine: string;
  updatedUtc: string;
}

export interface VaultDocument {
  formatVersion: number;
  folders: VaultFolder[];
  containers: SecretContainer[];
  services: ServiceBinding[];
  cards: VaultCardEntry[];
  addresses: VaultAddressEntry[];
  deletedIds: Record<string, string>;
  updatedUtc: string;
}

export function newId(): string {
  if (typeof crypto !== "undefined" && typeof crypto.randomUUID === "function") {
    return crypto.randomUUID().replace(/-/g, "");
  }
  const bytes = new Uint8Array(16);
  crypto.getRandomValues(bytes);
  return Array.from(bytes, (b) => b.toString(16).padStart(2, "0")).join("");
}

export function nowIso(): string {
  return new Date().toISOString();
}

export function createEmptyVault(): VaultDocument {
  return {
    formatVersion: 2,
    folders: [],
    containers: [],
    services: [],
    cards: [],
    addresses: [],
    deletedIds: {},
    updatedUtc: nowIso()
  };
}

function getAny(obj: Record<string, unknown>, ...keys: string[]): unknown {
  for (const k of keys) {
    if (k in obj && obj[k] !== undefined) return obj[k];
  }
  return undefined;
}

function str(v: unknown, fallback = ""): string {
  return typeof v === "string" ? v : fallback;
}

function strArr(v: unknown): string[] {
  return Array.isArray(v) ? v.filter((x): x is string => typeof x === "string" && x.trim().length > 0) : [];
}

/**
 * Normalizes both Vault v2 (camelCase/PascalCase) and legacy AuraBrowser Vault v1 (Passwords[]).
 */
export function normalizeVaultDocument(raw: unknown): VaultDocument {
  if (!raw || typeof raw !== "object") return createEmptyVault();
  const obj = raw as Record<string, unknown>;
  const ts = nowIso();

  const deletedRaw = getAny(obj, "deletedIds", "DeletedIds");
  const deletedIds: Record<string, string> = {};
  if (deletedRaw && typeof deletedRaw === "object") {
    for (const [k, v] of Object.entries(deletedRaw as Record<string, unknown>)) {
      if (typeof v === "string") deletedIds[k] = v;
    }
  }

  const foldersRaw = getAny(obj, "folders", "Folders");
  const folders: VaultFolder[] = Array.isArray(foldersRaw)
    ? foldersRaw.map((f) => {
        const r = (f ?? {}) as Record<string, unknown>;
        return {
          id: str(getAny(r, "id", "Id")) || newId(),
          name: str(getAny(r, "name", "Name")) || "Папка",
          updatedUtc: str(getAny(r, "updatedUtc", "UpdatedUtc"), ts)
        };
      })
    : [];

  const containersRaw = getAny(obj, "containers", "Containers");
  const servicesRaw = getAny(obj, "services", "Services");

  const containers: SecretContainer[] = Array.isArray(containersRaw)
    ? containersRaw.map((c) => {
        const r = (c ?? {}) as Record<string, unknown>;
        const histRaw = getAny(r, "history", "History");
        const fieldsRaw = getAny(r, "customFields", "CustomFields");
        return {
          id: str(getAny(r, "id", "Id")) || newId(),
          name: str(getAny(r, "name", "Name")) || "Контейнер",
          kind: (str(getAny(r, "kind", "Kind"), "password") as SecretKind),
          password: str(getAny(r, "password", "Password")),
          totpSecret: str(getAny(r, "totpSecret", "TotpSecret")),
          notes: str(getAny(r, "notes", "Notes")),
          customFields: Array.isArray(fieldsRaw)
            ? fieldsRaw.map((cf) => {
                const fr = (cf ?? {}) as Record<string, unknown>;
                return {
                  id: str(getAny(fr, "id", "Id")) || newId(),
                  name: str(getAny(fr, "name", "Name")),
                  value: str(getAny(fr, "value", "Value")),
                  isHidden: Boolean(getAny(fr, "isHidden", "IsHidden"))
                };
              })
            : [],
          tags: strArr(getAny(r, "tags", "Tags")),
          passwordUpdatedUtc: str(getAny(r, "passwordUpdatedUtc", "PasswordUpdatedUtc"), ts),
          history: Array.isArray(histRaw)
            ? histRaw.map((h) => {
                const hr = (h ?? {}) as Record<string, unknown>;
                return {
                  password: str(getAny(hr, "password", "Password")),
                  changedUtc: str(getAny(hr, "changedUtc", "ChangedUtc"), ts),
                  note: str(getAny(hr, "note", "Note")) || undefined
                };
              })
            : [],
          createdUtc: str(getAny(r, "createdUtc", "CreatedUtc"), ts),
          updatedUtc: str(getAny(r, "updatedUtc", "UpdatedUtc"), ts)
        };
      })
    : [];

  const services: ServiceBinding[] = Array.isArray(servicesRaw)
    ? servicesRaw.map((s) => {
        const r = (s ?? {}) as Record<string, unknown>;
        return {
          id: str(getAny(r, "id", "Id")) || newId(),
          containerId: str(getAny(r, "containerId", "ContainerId")),
          title: str(getAny(r, "title", "Title")) || "Сервис",
          kind: (str(getAny(r, "kind", "Kind"), "web") as ServiceKind),
          urls: strArr(getAny(r, "urls", "Urls")),
          appProcessNames: strArr(getAny(r, "appProcessNames", "AppProcessNames")),
          windowTitlePatterns: strArr(getAny(r, "windowTitlePatterns", "WindowTitlePatterns")),
          username: str(getAny(r, "username", "Username")),
          totpSecretOverride: str(getAny(r, "totpSecretOverride", "TotpSecretOverride")),
          autoTypeSequence: str(getAny(r, "autoTypeSequence", "AutoTypeSequence")),
          folderId: str(getAny(r, "folderId", "FolderId")),
          favorite: Boolean(getAny(r, "favorite", "Favorite")),
          tags: strArr(getAny(r, "tags", "Tags")),
          notes: str(getAny(r, "notes", "Notes")),
          lastUsedUtc: str(getAny(r, "lastUsedUtc", "LastUsedUtc")) || undefined,
          createdUtc: str(getAny(r, "createdUtc", "CreatedUtc"), ts),
          updatedUtc: str(getAny(r, "updatedUtc", "UpdatedUtc"), ts)
        };
      })
    : [];

  // Legacy AuraBrowser v1 Passwords migration
  const legacyPasswords = getAny(obj, "passwords", "Passwords");
  if (Array.isArray(legacyPasswords) && containers.length === 0 && services.length === 0) {
    for (const lp of legacyPasswords) {
      const r = (lp ?? {}) as Record<string, unknown>;
      const id = str(getAny(r, "id", "Id")) || newId();
      const title = str(getAny(r, "title", "Title")) || str(getAny(r, "origin", "Origin")) || "Запись";
      const url = str(getAny(r, "url", "Url")) || str(getAny(r, "origin", "Origin"));
      const createdUtc = str(getAny(r, "createdUtc", "CreatedUtc"), ts);
      const updatedUtc = str(getAny(r, "updatedUtc", "UpdatedUtc"), ts);
      const cId = `c_${id}`;
      containers.push({
        id: cId,
        name: title,
        kind: "password",
        password: str(getAny(r, "password", "Password")),
        totpSecret: str(getAny(r, "totpSecret", "TotpSecret")),
        notes: str(getAny(r, "notes", "Notes")),
        customFields: [],
        tags: [],
        passwordUpdatedUtc: updatedUtc,
        history: [],
        createdUtc,
        updatedUtc
      });
      services.push({
        id,
        containerId: cId,
        title,
        kind: "web",
        urls: url ? [url] : [],
        appProcessNames: [],
        windowTitlePatterns: [],
        username: str(getAny(r, "username", "Username")),
        totpSecretOverride: "",
        autoTypeSequence: "",
        folderId: "",
        favorite: false,
        tags: [],
        notes: "",
        createdUtc,
        updatedUtc
      });
    }
  }

  const cardsRaw = getAny(obj, "cards", "Cards");
  const cards: VaultCardEntry[] = Array.isArray(cardsRaw)
    ? cardsRaw.map((c) => {
        const r = (c ?? {}) as Record<string, unknown>;
        return {
          id: str(getAny(r, "id", "Id")) || newId(),
          label: str(getAny(r, "label", "Label")),
          cardholderName: str(getAny(r, "cardholderName", "CardholderName")),
          cardNumber: str(getAny(r, "cardNumber", "CardNumber")),
          expMonth: Number(getAny(r, "expMonth", "ExpMonth") ?? 1),
          expYear: Number(getAny(r, "expYear", "ExpYear") ?? 2028),
          brand: str(getAny(r, "brand", "Brand")),
          notes: str(getAny(r, "notes", "Notes")),
          updatedUtc: str(getAny(r, "updatedUtc", "UpdatedUtc"), ts)
        };
      })
    : [];

  const addrRaw = getAny(obj, "addresses", "Addresses");
  const addresses: VaultAddressEntry[] = Array.isArray(addrRaw)
    ? addrRaw.map((a) => {
        const r = (a ?? {}) as Record<string, unknown>;
        return {
          id: str(getAny(r, "id", "Id")) || newId(),
          label: str(getAny(r, "label", "Label")),
          fullName: str(getAny(r, "fullName", "FullName")),
          email: str(getAny(r, "email", "Email")),
          phone: str(getAny(r, "phone", "Phone")),
          country: str(getAny(r, "country", "Country")),
          city: str(getAny(r, "city", "City")),
          postalCode: str(getAny(r, "postalCode", "PostalCode")),
          addressLine: str(getAny(r, "addressLine", "AddressLine")),
          updatedUtc: str(getAny(r, "updatedUtc", "UpdatedUtc"), ts)
        };
      })
    : [];

  return {
    formatVersion: 2,
    folders,
    containers,
    services,
    cards,
    addresses,
    deletedIds,
    updatedUtc: str(getAny(obj, "updatedUtc", "UpdatedUtc"), ts)
  };
}

function mergeList<T extends { id: string; updatedUtc: string }>(
  local: T[],
  remote: T[],
  deleted: Record<string, string>
): T[] {
  const map = new Map<string, T>();
  for (const item of [...local, ...remote]) {
    const delAt = deleted[item.id];
    if (delAt && Date.parse(delAt) >= Date.parse(item.updatedUtc)) continue;
    const prev = map.get(item.id);
    if (!prev || Date.parse(item.updatedUtc) > Date.parse(prev.updatedUtc)) {
      map.set(item.id, item);
    }
  }
  return Array.from(map.values());
}

export function mergeVaultDocuments(local: VaultDocument, remote: VaultDocument): VaultDocument {
  const deletedIds: Record<string, string> = { ...local.deletedIds };
  for (const [id, dt] of Object.entries(remote.deletedIds)) {
    if (!deletedIds[id] || Date.parse(dt) > Date.parse(deletedIds[id])) {
      deletedIds[id] = dt;
    }
  }

  return {
    formatVersion: 2,
    folders: mergeList(local.folders, remote.folders, deletedIds),
    containers: mergeList(local.containers, remote.containers, deletedIds),
    services: mergeList(local.services, remote.services, deletedIds),
    cards: mergeList(local.cards, remote.cards, deletedIds),
    addresses: mergeList(local.addresses, remote.addresses, deletedIds),
    deletedIds,
    updatedUtc: nowIso()
  };
}

export interface PasswordStrengthResult {
  score: 0 | 1 | 2 | 3 | 4;
  label: string;
  entropyBits: number;
  tone: "danger" | "warning" | "accent" | "success";
}

export function evaluatePasswordStrength(pwd: string): PasswordStrengthResult {
  if (!pwd) return { score: 0, label: "Пустой", entropyBits: 0, tone: "danger" };
  let pool = 0;
  if (/[a-z]/.test(pwd)) pool += 26;
  if (/[A-Z]/.test(pwd)) pool += 26;
  if (/[0-9]/.test(pwd)) pool += 10;
  if (/[^a-zA-Z0-9]/.test(pwd)) pool += 32;
  const entropy = Math.round(pwd.length * Math.log2(Math.max(pool, 1)));

  if (pwd.length < 8 || entropy < 36) {
    return { score: 1, label: "Слабый", entropyBits: entropy, tone: "danger" };
  }
  if (entropy < 55) {
    return { score: 2, label: "Средний", entropyBits: entropy, tone: "warning" };
  }
  if (entropy < 75) {
    return { score: 3, label: "Хороший", entropyBits: entropy, tone: "accent" };
  }
  return { score: 4, label: "Надёжный", entropyBits: entropy, tone: "success" };
}

export interface GeneratePasswordOptions {
  mode: "random" | "passphrase";
  length: number;
  upper: boolean;
  lower: boolean;
  digits: boolean;
  symbols: boolean;
  avoidAmbiguous: boolean;
  wordCount: number;
  separator: string;
}

const WORDS = [
  "amber", "atlas", "aurora", "beacon", "breeze", "cedar", "cipher", "cloud",
  "cobalt", "comet", "coral", "crest", "crystal", "delta", "drift", "echo",
  "ember", "falcon", "fjord", "flame", "forest", "frost", "galaxy", "glacier",
  "granite", "harbor", "horizon", "indigo", "island", "jade", "kestrel", "lagoon",
  "lantern", "lumen", "marble", "meadow", "meteor", "mirage", "nebula", "nectar",
  "nordic", "obsidian", "onyx", "orbit", "osprey", "pebble", "phoenix", "pine",
  "planet", "prism", "pulse", "quartz", "raven", "ridge", "ripple", "river",
  "saffron", "sage", "sapphire", "shadow", "signal", "silver", "solstice", "spark",
  "spruce", "starlight", "stone", "storm", "summit", "timber", "topaz", "torrent",
  "tulip", "umbra", "valley", "velvet", "vertex", "voyager", "whisper", "zenith"
];

function randomInt(maxExclusive: number): number {
  const arr = new Uint32Array(1);
  const limit = Math.floor(0xffffffff / maxExclusive) * maxExclusive;
  while (true) {
    crypto.getRandomValues(arr);
    if (arr[0] < limit) return arr[0] % maxExclusive;
  }
}

export function generatePassword(opts: GeneratePasswordOptions): string {
  if (opts.mode === "passphrase") {
    const count = Math.max(3, Math.min(10, opts.wordCount || 4));
    const words: string[] = [];
    for (let i = 0; i < count; i++) {
      words.push(WORDS[randomInt(WORDS.length)]);
    }
    const sep = opts.separator ?? "-";
    return `${words.join(sep)}${randomInt(90) + 10}`;
  }

  let lower = "abcdefghijklmnopqrstuvwxyz";
  let upper = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
  let digits = "0123456789";
  const symbols = "!@#$%^&*-_=+?:";
  if (opts.avoidAmbiguous) {
    lower = lower.replace(/[lo]/g, "");
    upper = upper.replace(/[IO]/g, "");
    digits = digits.replace(/[01]/g, "");
  }

  const pools: string[] = [];
  if (opts.lower) pools.push(lower);
  if (opts.upper) pools.push(upper);
  if (opts.digits) pools.push(digits);
  if (opts.symbols) pools.push(symbols);
  if (pools.length === 0) pools.push(lower, upper, digits);

  const all = pools.join("");
  const len = Math.max(6, Math.min(64, opts.length || 20));
  const chars: string[] = [];
  for (const p of pools) {
    if (chars.length < len) chars.push(p[randomInt(p.length)]);
  }
  while (chars.length < len) {
    chars.push(all[randomInt(all.length)]);
  }
  for (let i = chars.length - 1; i > 0; i--) {
    const j = randomInt(i + 1);
    [chars[i], chars[j]] = [chars[j], chars[i]];
  }
  return chars.join("");
}

export interface DuplicateGroup {
  password: string;
  containers: SecretContainer[];
}

export interface VaultAuditReport {
  weakContainers: SecretContainer[];
  duplicateGroups: DuplicateGroup[];
  staleContainers: SecretContainer[];
  servicesWithoutTotp: ServiceBinding[];
}

export function auditVault(doc: VaultDocument): VaultAuditReport {
  const weakContainers: SecretContainer[] = [];
  const staleContainers: SecretContainer[] = [];
  const byPassword = new Map<string, SecretContainer[]>();
  const nowMs = Date.now();
  const staleMs = 180 * 24 * 3600 * 1000;

  for (const c of doc.containers) {
    if (c.kind === "note") continue;
    const s = evaluatePasswordStrength(c.password);
    if (s.score <= 1) weakContainers.push(c);

    const pwdTime = Date.parse(c.passwordUpdatedUtc || c.updatedUtc);
    if (!Number.isNaN(pwdTime) && nowMs - pwdTime > staleMs) {
      staleContainers.push(c);
    }

    if (c.password && c.password.length > 0) {
      const list = byPassword.get(c.password) ?? [];
      list.push(c);
      byPassword.set(c.password, list);
    }
  }

  const duplicateGroups: DuplicateGroup[] = [];
  for (const [password, list] of byPassword.entries()) {
    if (list.length > 1) {
      duplicateGroups.push({ password, containers: list });
    }
  }

  const containerMap = new Map(doc.containers.map((c) => [c.id, c]));
  const servicesWithoutTotp = doc.services.filter((svc) => {
    const c = containerMap.get(svc.containerId);
    return !svc.totpSecretOverride && !(c?.totpSecret);
  });

  return { weakContainers, duplicateGroups, staleContainers, servicesWithoutTotp };
}

export function extractDomain(url: string): string {
  const raw = url.trim();
  if (!raw) return "";
  try {
    const normalized = /^https?:\/\//i.test(raw) ? raw : `https://${raw}`;
    return new URL(normalized).hostname.replace(/^www\./i, "");
  } catch {
    return raw.replace(/^https?:\/\//i, "").split("/")[0];
  }
}

function parseCsvRows(text: string): string[][] {
  const rows: string[][] = [];
  let row: string[] = [];
  let cell = "";
  let inQuotes = false;
  for (let i = 0; i < text.length; i++) {
    const ch = text[i];
    if (inQuotes) {
      if (ch === '"' && text[i + 1] === '"') {
        cell += '"';
        i++;
      } else if (ch === '"') {
        inQuotes = false;
      } else {
        cell += ch;
      }
    } else if (ch === '"') {
      inQuotes = true;
    } else if (ch === ",") {
      row.push(cell);
      cell = "";
    } else if (ch === "\n" || ch === "\r") {
      if (ch === "\r" && text[i + 1] === "\n") i++;
      row.push(cell);
      if (row.some((x) => x.length > 0)) rows.push(row);
      row = [];
      cell = "";
    } else {
      cell += ch;
    }
  }
  if (cell.length > 0 || row.length > 0) {
    row.push(cell);
    if (row.some((x) => x.length > 0)) rows.push(row);
  }
  return rows;
}

export function importCsvIntoVault(
  csvText: string,
  current: VaultDocument,
  groupIdenticalPasswords: boolean
): { next: VaultDocument; importedServices: number; createdContainers: number } {
  const rows = parseCsvRows(csvText);
  if (rows.length < 2) {
    return { next: current, importedServices: 0, createdContainers: 0 };
  }

  const headers = rows[0].map((h) => h.trim().toLowerCase());
  const idx = (...names: string[]) => {
    for (const n of names) {
      const i = headers.indexOf(n);
      if (i >= 0) return i;
    }
    return -1;
  };

  const iName = idx("name", "title", "service", "login_name");
  const iUrl = idx("url", "login_uri", "origin", "website");
  const iUser = idx("username", "login_username", "login", "email");
  const iPass = idx("password", "login_password");
  const iTotp = idx("totp", "login_totp", "otp");
  const iNote = idx("note", "notes", "extra");

  const next: VaultDocument = {
    ...current,
    containers: [...current.containers],
    services: [...current.services],
    updatedUtc: nowIso()
  };

  const ts = nowIso();
  const existingByPass = new Map<string, SecretContainer>();
  if (groupIdenticalPasswords) {
    for (const c of next.containers) {
      if (c.password && !existingByPass.has(c.password)) existingByPass.set(c.password, c);
    }
  }

  let importedServices = 0;
  let createdContainers = 0;

  for (let r = 1; r < rows.length; r++) {
    const row = rows[r];
    const url = iUrl >= 0 ? (row[iUrl] ?? "").trim() : "";
    const username = iUser >= 0 ? (row[iUser] ?? "").trim() : "";
    const password = iPass >= 0 ? (row[iPass] ?? "") : "";
    const totp = iTotp >= 0 ? (row[iTotp] ?? "").trim() : "";
    const note = iNote >= 0 ? (row[iNote] ?? "").trim() : "";
    const rawName = iName >= 0 ? (row[iName] ?? "").trim() : "";
    const title = rawName || extractDomain(url) || username || `Сервис ${r}`;

    if (!url && !username && !password) continue;

    let container: SecretContainer | undefined =
      groupIdenticalPasswords && password ? existingByPass.get(password) : undefined;

    if (!container) {
      container = {
        id: newId(),
        name: title,
        kind: "password",
        password,
        totpSecret: totp,
        notes: note,
        customFields: [],
        tags: [],
        passwordUpdatedUtc: ts,
        history: [],
        createdUtc: ts,
        updatedUtc: ts
      };
      next.containers.push(container);
      if (groupIdenticalPasswords && password) existingByPass.set(password, container);
      createdContainers++;
    }

    next.services.push({
      id: newId(),
      containerId: container.id,
      title,
      kind: url ? "web" : "desktop",
      urls: url ? [url] : [],
      appProcessNames: [],
      windowTitlePatterns: [],
      username,
      totpSecretOverride: "",
      autoTypeSequence: "",
      folderId: "",
      favorite: false,
      tags: [],
      notes: note,
      createdUtc: ts,
      updatedUtc: ts
    });
    importedServices++;
  }

  return { next, importedServices, createdContainers };
}

export function exportVaultAsCsv(doc: VaultDocument): string {
  const esc = (v: string) => `"${(v ?? "").replace(/"/g, '""')}"`;
  const containerMap = new Map(doc.containers.map((c) => [c.id, c]));
  const lines = ["name,url,username,password,totp,container,note"];
  for (const s of doc.services) {
    const c = containerMap.get(s.containerId);
    lines.push(
      [
        esc(s.title),
        esc(s.urls[0] ?? ""),
        esc(s.username),
        esc(c?.password ?? ""),
        esc(s.totpSecretOverride || c?.totpSecret || ""),
        esc(c?.name ?? ""),
        esc(s.notes || c?.notes || "")
      ].join(",")
    );
  }
  return lines.join("\n");
}
