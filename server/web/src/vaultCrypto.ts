/**
 * Client-side Zero-Knowledge E2EE cryptography compatible with AuraBrowser / Windows Client VaultCrypto:
 * PBKDF2-SHA256 (600,000 iterations) + GZip + AES-256-GCM.
 */

export interface EncryptedEnvelope {
  version: number;
  kdf: string;
  iterations: number;
  saltBase64: string;
  nonceBase64: string;
  tagBase64: string;
  ciphertextBase64: string;
  compressed: boolean;
}

const DEFAULT_ITERATIONS = 600_000;
const TAG_BYTES = 16;

function bytesToBase64(bytes: Uint8Array): string {
  let bin = "";
  const chunk = 0x8000;
  for (let i = 0; i < bytes.length; i += chunk) {
    bin += String.fromCharCode(...bytes.subarray(i, i + chunk));
  }
  return btoa(bin);
}

function base64ToBytes(b64: string): Uint8Array {
  const bin = atob(b64);
  const bytes = new Uint8Array(bin.length);
  for (let i = 0; i < bin.length; i++) {
    bytes[i] = bin.charCodeAt(i);
  }
  return bytes;
}

async function gzipCompress(data: Uint8Array): Promise<Uint8Array> {
  const cs = new CompressionStream("gzip");
  const outPromise = new Response(cs.readable).arrayBuffer();
  const writer = cs.writable.getWriter();
  await writer.write(data as unknown as BufferSource);
  await writer.close();
  return new Uint8Array(await outPromise);
}

async function gzipDecompress(data: Uint8Array): Promise<Uint8Array> {
  const ds = new DecompressionStream("gzip");
  const outPromise = new Response(ds.readable).arrayBuffer();
  const writer = ds.writable.getWriter();
  await writer.write(data as unknown as BufferSource);
  await writer.close();
  return new Uint8Array(await outPromise);
}

async function deriveAesKey(passphrase: string, salt: Uint8Array, iterations: number): Promise<CryptoKey> {
  const keyMaterial = await crypto.subtle.importKey(
    "raw",
    new TextEncoder().encode(passphrase),
    "PBKDF2",
    false,
    ["deriveKey"]
  );
  return crypto.subtle.deriveKey(
    {
      name: "PBKDF2",
      salt: salt as unknown as BufferSource,
      iterations,
      hash: "SHA-256"
    },
    keyMaterial,
    { name: "AES-GCM", length: 256 },
    false,
    ["encrypt", "decrypt"]
  );
}

export async function encryptEnvelopeJson<T>(
  data: T,
  passphrase: string,
  iterations = DEFAULT_ITERATIONS
): Promise<EncryptedEnvelope> {
  const jsonBytes = new TextEncoder().encode(JSON.stringify(data));
  const payload = await gzipCompress(jsonBytes);
  const salt = crypto.getRandomValues(new Uint8Array(16));
  const nonce = crypto.getRandomValues(new Uint8Array(12));
  const key = await deriveAesKey(passphrase, salt, iterations);

  const encryptedBuf = await crypto.subtle.encrypt(
    { name: "AES-GCM", iv: nonce as unknown as BufferSource, tagLength: 128 },
    key,
    payload as unknown as BufferSource
  );
  const combined = new Uint8Array(encryptedBuf);
  const ciphertext = combined.subarray(0, combined.length - TAG_BYTES);
  const tag = combined.subarray(combined.length - TAG_BYTES);

  return {
    version: 1,
    kdf: "pbkdf2-sha256",
    iterations,
    saltBase64: bytesToBase64(salt),
    nonceBase64: bytesToBase64(nonce),
    tagBase64: bytesToBase64(tag),
    ciphertextBase64: bytesToBase64(ciphertext),
    compressed: true
  };
}

export async function decryptEnvelopeJson<T>(envelope: EncryptedEnvelope, passphrase: string): Promise<T> {
  const salt = base64ToBytes(envelope.saltBase64);
  const nonce = base64ToBytes(envelope.nonceBase64);
  const tag = base64ToBytes(envelope.tagBase64);
  const ciphertext = base64ToBytes(envelope.ciphertextBase64);

  const combined = new Uint8Array(ciphertext.length + tag.length);
  combined.set(ciphertext, 0);
  combined.set(tag, ciphertext.length);

  const key = await deriveAesKey(passphrase, salt, envelope.iterations || DEFAULT_ITERATIONS);
  const decryptedBuf = await crypto.subtle.decrypt(
    { name: "AES-GCM", iv: nonce as unknown as BufferSource, tagLength: 128 },
    key,
    combined as unknown as BufferSource
  );
  let plainBytes: Uint8Array = new Uint8Array(decryptedBuf);
  if (envelope.compressed) {
    plainBytes = await gzipDecompress(plainBytes);
  }
  return JSON.parse(new TextDecoder().decode(plainBytes)) as T;
}

// --- RFC 6238 TOTP (SHA-1, 6 digits, 30s) ---
const BASE32_ALPHABET = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

function decodeBase32(input: string): Uint8Array {
  let clean = input.trim();
  if (clean.toLowerCase().startsWith("otpauth://")) {
    try {
      const url = new URL(clean);
      clean = url.searchParams.get("secret") ?? clean;
    } catch {
      /* ignore */
    }
  }
  clean = clean.toUpperCase().replace(/[^A-Z2-7]/g, "");
  const out: number[] = [];
  let bits = 0;
  let value = 0;
  for (const ch of clean) {
    const idx = BASE32_ALPHABET.indexOf(ch);
    if (idx < 0) continue;
    value = (value << 5) | idx;
    bits += 5;
    if (bits >= 8) {
      out.push((value >>> (bits - 8)) & 0xff);
      bits -= 8;
    }
  }
  return new Uint8Array(out);
}

export async function generateTotpCode(secretRaw: string): Promise<{ code: string; remainingSec: number } | null> {
  const secretBytes = decodeBase32(secretRaw);
  if (secretBytes.length === 0) return null;

  const epochSec = Math.floor(Date.now() / 1000);
  const step = Math.floor(epochSec / 30);
  const remainingSec = 30 - (epochSec % 30);

  const counter = new Uint8Array(8);
  let tmp = step;
  for (let i = 7; i >= 0; i--) {
    counter[i] = tmp & 0xff;
    tmp = Math.floor(tmp / 256);
  }

  const key = await crypto.subtle.importKey(
    "raw",
    secretBytes as unknown as BufferSource,
    { name: "HMAC", hash: "SHA-1" },
    false,
    ["sign"]
  );
  const sig = new Uint8Array(await crypto.subtle.sign("HMAC", key, counter as unknown as BufferSource));
  const offset = sig[sig.length - 1] & 0x0f;
  const binary =
    ((sig[offset] & 0x7f) << 24) |
    ((sig[offset + 1] & 0xff) << 16) |
    ((sig[offset + 2] & 0xff) << 8) |
    (sig[offset + 3] & 0xff);
  const code = String(binary % 1_000_000).padStart(6, "0");
  return { code, remainingSec };
}

// --- One-time Master Password persistence on trusted browser via non-extractable IndexedDB key ---
const IDB_NAME = "auracloud_vault_keystore";
const IDB_STORE = "keys";

function openKeyDb(): Promise<IDBDatabase> {
  return new Promise((resolve, reject) => {
    const req = indexedDB.open(IDB_NAME, 1);
    req.onupgradeneeded = () => {
      if (!req.result.objectStoreNames.contains(IDB_STORE)) {
        req.result.createObjectStore(IDB_STORE);
      }
    };
    req.onsuccess = () => resolve(req.result);
    req.onerror = () => reject(req.error);
  });
}

async function getOrCreateDeviceWrapKey(username: string): Promise<CryptoKey | null> {
  if (typeof indexedDB === "undefined" || !crypto.subtle) return null;
  const db = await openKeyDb();
  const keyId = `wrap_${username.toLowerCase()}`;
  const existing = await new Promise<CryptoKey | undefined>((resolve, reject) => {
    const tx = db.transaction(IDB_STORE, "readonly");
    const req = tx.objectStore(IDB_STORE).get(keyId);
    req.onsuccess = () => resolve(req.result as CryptoKey | undefined);
    req.onerror = () => reject(req.error);
  });
  if (existing) return existing;

  const created = await crypto.subtle.generateKey({ name: "AES-GCM", length: 256 }, false, ["encrypt", "decrypt"]);
  await new Promise<void>((resolve, reject) => {
    const tx = db.transaction(IDB_STORE, "readwrite");
    const req = tx.objectStore(IDB_STORE).put(created, keyId);
    req.onsuccess = () => resolve();
    req.onerror = () => reject(req.error);
  });
  return created;
}

export async function saveRememberedMasterPassphrase(username: string, passphrase: string): Promise<void> {
  try {
    const key = await getOrCreateDeviceWrapKey(username);
    if (!key) return;
    const iv = crypto.getRandomValues(new Uint8Array(12));
    const ct = new Uint8Array(
      await crypto.subtle.encrypt(
        { name: "AES-GCM", iv: iv as unknown as BufferSource },
        key,
        new TextEncoder().encode(passphrase) as unknown as BufferSource
      )
    );
    localStorage.setItem(
      `auracloud_vault_remember_${username.toLowerCase()}`,
      JSON.stringify({ iv: bytesToBase64(iv), ct: bytesToBase64(ct) })
    );
  } catch {
    /* ignore if IndexedDB/WebCrypto restricted (e.g., insecure HTTP without localhost) */
  }
}

export async function loadRememberedMasterPassphrase(username: string): Promise<string | null> {
  try {
    const raw = localStorage.getItem(`auracloud_vault_remember_${username.toLowerCase()}`);
    if (!raw) return null;
    const parsed = JSON.parse(raw) as { iv: string; ct: string };
    const key = await getOrCreateDeviceWrapKey(username);
    if (!key) return null;
    const plain = await crypto.subtle.decrypt(
      { name: "AES-GCM", iv: base64ToBytes(parsed.iv) as unknown as BufferSource },
      key,
      base64ToBytes(parsed.ct) as unknown as BufferSource
    );
    return new TextDecoder().decode(plain);
  } catch {
    return null;
  }
}

export function clearRememberedMasterPassphrase(username: string): void {
  localStorage.removeItem(`auracloud_vault_remember_${username.toLowerCase()}`);
}
