import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import {
  AlertTriangle,
  ArrowLeft,
  Check,
  ChevronDown,
  Clock,
  Copy,
  CreditCard,
  Download,
  Eye,
  EyeOff,
  FileText,
  FolderPlus,
  GitMerge,
  Globe,
  History,
  KeyRound,
  Layers,
  Link2,
  Lock,
  Monitor,
  Plus,
  RefreshCw,
  Search,
  Settings,
  ShieldCheck,
  Star,
  Trash2,
  Unlink,
  Upload,
  Wand2
} from "lucide-react";
import { api, formatDate } from "../api";
import {
  clearRememberedMasterPassphrase,
  decryptEnvelopeJson,
  encryptEnvelopeJson,
  generateTotpCode,
  loadRememberedMasterPassphrase,
  saveRememberedMasterPassphrase,
  type EncryptedEnvelope
} from "../vaultCrypto";
import {
  auditVault,
  createEmptyVault,
  evaluatePasswordStrength,
  exportVaultAsCsv,
  extractDomain,
  generatePassword,
  importCsvIntoVault,
  mergeVaultDocuments,
  newId,
  normalizeVaultDocument,
  nowIso,
  type GeneratePasswordOptions,
  type SecretContainer,
  type SecretKind,
  type ServiceBinding,
  type ServiceKind,
  type VaultCardEntry,
  type VaultDocument
} from "../vaultModels";

type VaultSubTab = "services" | "containers" | "cards" | "security";
type ServiceFilter = "all" | "favorites" | "shared" | "desktop" | string;

interface PasswordsViewProps {
  username: string;
  publicWebUrl?: string;
  notify: (text: string) => void;
}

const DEFAULT_GEN_OPTS: GeneratePasswordOptions = {
  mode: "random",
  length: 20,
  upper: true,
  lower: true,
  digits: true,
  symbols: true,
  avoidAmbiguous: true,
  wordCount: 4,
  separator: "-"
};

export function PasswordsView({ username, publicWebUrl, notify }: PasswordsViewProps) {
  const hasWebCrypto = typeof window !== "undefined" && Boolean(window.crypto?.subtle);

  const [loading, setLoading] = useState(true);
  const [hasRemoteVault, setHasRemoteVault] = useState(false);
  const [remoteEnvelope, setRemoteEnvelope] = useState<EncryptedEnvelope | null>(null);
  const [revision, setRevision] = useState(0);
  const [lastSyncIso, setLastSyncIso] = useState<string | null>(null);
  const [syncing, setSyncing] = useState(false);

  const [masterPass, setMasterPass] = useState<string | null>(null);
  const [unlockInput, setUnlockInput] = useState("");
  const [unlockConfirm, setUnlockConfirm] = useState("");
  const [rememberDevice, setRememberDevice] = useState(true);
  const [unlockError, setUnlockError] = useState<string | null>(null);
  const [unlockBusy, setUnlockBusy] = useState(false);

  const [vault, setVault] = useState<VaultDocument | null>(null);
  const [subTab, setSubTab] = useState<VaultSubTab>("services");
  const [search, setSearch] = useState("");
  const [filter, setFilter] = useState<ServiceFilter>("all");
  const [selectedServiceId, setSelectedServiceId] = useState<string | null>(null);
  const [selectedContainerId, setSelectedContainerId] = useState<string | null>(null);

  const [revealSecret, setRevealSecret] = useState(false);
  const [totpCache, setTotpCache] = useState<Record<string, { code: string; remainingSec: number }>>({});
  const [copiedKey, setCopiedKey] = useState<string | null>(null);

  // Generator state
  const [genOpts, setGenOpts] = useState<GeneratePasswordOptions>(DEFAULT_GEN_OPTS);
  const [generatedPwd, setGeneratedPwd] = useState(() =>
    typeof crypto !== "undefined" ? generatePassword(DEFAULT_GEN_OPTS) : ""
  );

  // Unified Settings Modal (Change Master Password, Folders, Import/Export, Reset)
  const [settingsOpen, setSettingsOpen] = useState(false);
  const [curMasterInput, setCurMasterInput] = useState("");
  const [newMasterInput, setNewMasterInput] = useState("");
  const [newMasterConfirm, setNewMasterConfirm] = useState("");
  const [changeMasterBusy, setChangeMasterBusy] = useState(false);
  const [importCsvText, setImportCsvText] = useState("");
  const [importGroupDuplicates, setImportGroupDuplicates] = useState(true);
  const [newFolderName, setNewFolderName] = useState("");

  // Card editor
  const [editingCardId, setEditingCardId] = useState<string | null>(null);

  const clipboardTimerRef = useRef<number | null>(null);
  const fileInputRef = useRef<HTMLInputElement | null>(null);

  const saveVaultToServer = useCallback(
    async (nextDoc: VaultDocument, passphrase: string, baseRevision: number): Promise<boolean> => {
      setSyncing(true);
      try {
        const envelope = await encryptEnvelopeJson(nextDoc, passphrase);
        const res = await api.putVaultState({
          envelope,
          expectedRevision: baseRevision,
          deviceId: "web-portal",
          deviceName: "Веб-портал AuraCloud",
          recoveryPassphrase: passphrase
        });
        if (res.conflict && res.current?.envelope) {
          const remoteDoc = normalizeVaultDocument(
            await decryptEnvelopeJson<unknown>(res.current.envelope, passphrase)
          );
          const merged = mergeVaultDocuments(nextDoc, remoteDoc);
          const mergedEnv = await encryptEnvelopeJson(merged, passphrase);
          const retry = await api.putVaultState({
            envelope: mergedEnv,
            expectedRevision: res.current.revision,
            deviceId: "web-portal",
            deviceName: "Веб-портал AuraCloud",
            recoveryPassphrase: passphrase
          });
          if (!retry.conflict) {
            setVault(merged);
            setRevision(retry.revision);
            setLastSyncIso(retry.updatedUtc ?? nowIso());
            setHasRemoteVault(true);
            return true;
          }
          return false;
        } else if (!res.conflict) {
          setRevision(res.revision);
          setLastSyncIso(res.updatedUtc ?? nowIso());
          setHasRemoteVault(true);
          return true;
        }
        return false;
      } catch (e) {
        notify(e instanceof Error ? e.message : "Не удалось сохранить сейф на сервер.");
        return false;
      } finally {
        setSyncing(false);
      }
    },
    [notify]
  );

  const commitVault = useCallback(
    (updater: (prev: VaultDocument) => VaultDocument) => {
      if (!vault || !masterPass) return;
      const next = updater(vault);
      next.updatedUtc = nowIso();
      setVault(next);
      void saveVaultToServer(next, masterPass, revision);
    },
    [vault, masterPass, revision, saveVaultToServer]
  );

  const loadRemoteState = useCallback(async () => {
    setLoading(true);
    try {
      const state = await api.getVaultState();
      setRevision(state.revision ?? 0);
      setLastSyncIso(state.updatedUtc ?? null);
      if (state.envelope) {
        setHasRemoteVault(true);
        setRemoteEnvelope(state.envelope);
        if (hasWebCrypto) {
          const remembered = await loadRememberedMasterPassphrase(username);
          if (remembered) {
            try {
              const raw = await decryptEnvelopeJson<unknown>(state.envelope, remembered);
              setMasterPass(remembered);
              setVault(normalizeVaultDocument(raw));
              void api.syncVaultRecovery(remembered).catch(() => {});
            } catch {
              clearRememberedMasterPassphrase(username);
            }
          }
        }
      } else {
        setHasRemoteVault(false);
        setRemoteEnvelope(null);
      }
    } catch (e) {
      notify(e instanceof Error ? e.message : "Не удалось загрузить сейф.");
    } finally {
      setLoading(false);
    }
  }, [hasWebCrypto, notify, username]);

  useEffect(() => {
    void loadRemoteState();
  }, [loadRemoteState]);

  // Автосинхронизация сейфа (опрос ревизии каждые 4 сек + при возврате фокуса во вкладку)
  useEffect(() => {
    if (!hasWebCrypto) return;
    let cancelled = false;
    let busy = false;

    const checkAndPull = async () => {
      if (cancelled || busy || document.hidden) return;
      busy = true;
      try {
        const revInfo = await api.getVaultRevision();
        if (cancelled) return;
        if ((revInfo.revision ?? 0) === revision) return;

        if (!masterPass || !vault) {
          await loadRemoteState();
          return;
        }

        const state = await api.getVaultState();
        if (cancelled) return;
        if (!state.envelope) {
          setHasRemoteVault(false);
          setRemoteEnvelope(null);
          setRevision(0);
          return;
        }
        try {
          const remoteDoc = normalizeVaultDocument(await decryptEnvelopeJson<unknown>(state.envelope, masterPass));
          const merged = mergeVaultDocuments(vault, remoteDoc);
          setVault(merged);
          setRevision(state.revision ?? 0);
          setLastSyncIso(state.updatedUtc ?? nowIso());
          setHasRemoteVault(true);
          setRemoteEnvelope(state.envelope);
        } catch {
          clearRememberedMasterPassphrase(username);
          setMasterPass(null);
          setVault(null);
          setRemoteEnvelope(state.envelope);
          setRevision(state.revision ?? 0);
          notify("Мастер-пароль был изменён. Введите новый мастер-пароль.");
        }
      } catch {
        // Игнорируем фоновые сетевые ошибки
      } finally {
        busy = false;
      }
    };

    const timer = window.setInterval(() => void checkAndPull(), 4000);
    const onFocusOrVis = () => {
      if (!document.hidden) void checkAndPull();
    };
    window.addEventListener("focus", onFocusOrVis);
    document.addEventListener("visibilitychange", onFocusOrVis);

    return () => {
      cancelled = true;
      window.clearInterval(timer);
      window.removeEventListener("focus", onFocusOrVis);
      document.removeEventListener("visibilitychange", onFocusOrVis);
    };
  }, [hasWebCrypto, revision, masterPass, vault, username, loadRemoteState, notify]);

  const handleSyncPull = async () => {
    if (!masterPass || !vault) {
      await loadRemoteState();
      return;
    }
    setSyncing(true);
    try {
      const state = await api.getVaultState();
      if (!state.envelope) {
        await saveVaultToServer(vault, masterPass, state.revision ?? 0);
        return;
      }
      if ((state.revision ?? 0) !== revision) {
        try {
          const remoteDoc = normalizeVaultDocument(await decryptEnvelopeJson<unknown>(state.envelope, masterPass));
          const merged = mergeVaultDocuments(vault, remoteDoc);
          setVault(merged);
          await saveVaultToServer(merged, masterPass, state.revision ?? 0);
          notify("Сейф синхронизирован.");
        } catch {
          clearRememberedMasterPassphrase(username);
          setMasterPass(null);
          setVault(null);
          setRemoteEnvelope(state.envelope);
          notify("Мастер-пароль был изменён на другом устройстве. Введите новый пароль.");
        }
      } else {
        setLastSyncIso(state.updatedUtc ?? lastSyncIso);
        notify("Сейф актуален.");
      }
    } catch (e) {
      notify(e instanceof Error ? e.message : "Ошибка синхронизации.");
    } finally {
      setSyncing(false);
    }
  };

  const handleUnlockOrCreate = async (ev: React.FormEvent) => {
    ev.preventDefault();
    if (!hasWebCrypto) return;
    setUnlockError(null);

    if (!unlockInput || unlockInput.length < 4) {
      setUnlockError("Введите мастер-пароль (минимум 4 символа).");
      return;
    }
    if (!hasRemoteVault && unlockInput !== unlockConfirm) {
      setUnlockError("Пароли не совпадают.");
      return;
    }

    setUnlockBusy(true);
    try {
      if (hasRemoteVault && remoteEnvelope) {
        const raw = await decryptEnvelopeJson<unknown>(remoteEnvelope, unlockInput);
        setVault(normalizeVaultDocument(raw));
        setMasterPass(unlockInput);
        if (rememberDevice) await saveRememberedMasterPassphrase(username, unlockInput);
        void api.syncVaultRecovery(unlockInput).catch(() => {});
        setUnlockInput("");
        setUnlockConfirm("");
        notify("Сейф разблокирован.");
      } else {
        const empty = createEmptyVault();
        setVault(empty);
        setMasterPass(unlockInput);
        if (rememberDevice) await saveRememberedMasterPassphrase(username, unlockInput);
        await saveVaultToServer(empty, unlockInput, revision);
        setUnlockInput("");
        setUnlockConfirm("");
        notify("Зашифрованный сейф создан.");
      }
    } catch {
      setUnlockError("Неверный мастер-пароль.");
    } finally {
      setUnlockBusy(false);
    }
  };

  const handleChangeMasterPassword = async (ev: React.FormEvent) => {
    ev.preventDefault();
    if (!vault || !masterPass) return;

    if (curMasterInput !== masterPass) {
      notify("Текущий мастер-пароль указан неверно.");
      return;
    }
    if (newMasterInput.length < 4) {
      notify("Новый мастер-пароль должен содержать минимум 4 символа.");
      return;
    }
    if (newMasterInput !== newMasterConfirm) {
      notify("Новые пароли не совпадают.");
      return;
    }

    setChangeMasterBusy(true);
    try {
      const nextDoc = { ...vault, updatedUtc: nowIso() };
      const newEnv = await encryptEnvelopeJson(nextDoc, newMasterInput);
      const res = await api.putVaultState({
        envelope: newEnv,
        expectedRevision: revision,
        deviceId: "web-portal",
        deviceName: "Веб-портал AuraCloud",
        recoveryPassphrase: newMasterInput
      });
      if (res.conflict) {
        const retry = await api.putVaultState({
          envelope: newEnv,
          expectedRevision: res.current?.revision ?? revision,
          deviceId: "web-portal",
          deviceName: "Веб-портал AuraCloud",
          recoveryPassphrase: newMasterInput
        });
        if (!retry.conflict) {
          setRevision(retry.revision);
          setLastSyncIso(retry.updatedUtc ?? nowIso());
        }
      } else {
        setRevision(res.revision);
        setLastSyncIso(res.updatedUtc ?? nowIso());
      }

      setMasterPass(newMasterInput);
      setRemoteEnvelope(newEnv);
      await saveRememberedMasterPassphrase(username, newMasterInput);
      setCurMasterInput("");
      setNewMasterInput("");
      setNewMasterConfirm("");
      notify("Мастер-пароль успешно изменён на сервере.");
    } catch (e) {
      notify(e instanceof Error ? e.message : "Не удалось сменить мастер-пароль.");
    } finally {
      setChangeMasterBusy(false);
    }
  };

  const handleResetVault = async () => {
    if (!window.confirm("Сбросить зашифрованный сейф на сервере? Резервная копия останется в истории сервера, но текущий список в интерфейсе очистится.")) {
      return;
    }
    try {
      await api.resetVaultState();
      clearRememberedMasterPassphrase(username);
      setMasterPass(null);
      setVault(null);
      setRemoteEnvelope(null);
      setHasRemoteVault(false);
      setRevision(0);
      setSettingsOpen(false);
      notify("Сейф сброшен. Задайте новый мастер-пароль.");
    } catch (e) {
      notify(e instanceof Error ? e.message : "Не удалось сбросить сейф.");
    }
  };

  const handleLock = () => {
    clearRememberedMasterPassphrase(username);
    setMasterPass(null);
    setVault(null);
    setSelectedServiceId(null);
    setSelectedContainerId(null);
    setRevealSecret(false);
    setSettingsOpen(false);
    notify("Сейф заблокирован.");
  };

  const copySecret = async (value: string, label: string, key: string, autoClear = false) => {
    if (!value) return;
    try {
      await navigator.clipboard.writeText(value);
      setCopiedKey(key);
      setTimeout(() => setCopiedKey((prev) => (prev === key ? null : prev)), 1800);
      notify(autoClear ? `${label} скопирован (очистится через 25 с).` : `${label} скопирован.`);
      if (autoClear) {
        if (clipboardTimerRef.current) window.clearTimeout(clipboardTimerRef.current);
        clipboardTimerRef.current = window.setTimeout(() => {
          navigator.clipboard.writeText("").catch(() => {});
        }, 25_000);
      }
    } catch {
      notify("Не удалось скопировать.");
    }
  };

  const selectedService = useMemo(
    () => vault?.services.find((s) => s.id === selectedServiceId) ?? null,
    [vault, selectedServiceId]
  );
  const selectedContainer = useMemo(
    () => vault?.containers.find((c) => c.id === selectedContainerId) ?? null,
    [vault, selectedContainerId]
  );

  useEffect(() => {
    if (!vault || !hasWebCrypto) return;
    const secretsToTick = new Set<string>();
    for (const s of vault.services) {
      const c = vault.containers.find((x) => x.id === s.containerId);
      const sec = s.totpSecretOverride || c?.totpSecret;
      if (sec) secretsToTick.add(sec);
    }
    for (const c of vault.containers) {
      if (c.totpSecret) secretsToTick.add(c.totpSecret);
    }
    if (secretsToTick.size === 0) return;

    let cancelled = false;
    const tick = async () => {
      const next: Record<string, { code: string; remainingSec: number }> = {};
      for (const sec of secretsToTick) {
        const res = await generateTotpCode(sec).catch(() => null);
        if (res) next[sec] = res;
      }
      if (!cancelled) setTotpCache(next);
    };
    void tick();
    const id = window.setInterval(() => void tick(), 1000);
    return () => {
      cancelled = true;
      window.clearInterval(id);
    };
  }, [vault, hasWebCrypto]);

  const containerUsageMap = useMemo(() => {
    const map = new Map<string, ServiceBinding[]>();
    if (!vault) return map;
    for (const s of vault.services) {
      const arr = map.get(s.containerId) ?? [];
      arr.push(s);
      map.set(s.containerId, arr);
    }
    return map;
  }, [vault]);

  const filteredServices = useMemo(() => {
    if (!vault) return [];
    const q = search.trim().toLowerCase();
    return vault.services
      .filter((s) => {
        if (filter === "favorites" && !s.favorite) return false;
        if (filter === "desktop" && s.kind === "web") return false;
        if (filter === "shared" && (containerUsageMap.get(s.containerId)?.length ?? 0) < 2) return false;
        if (
          filter !== "all" &&
          filter !== "favorites" &&
          filter !== "desktop" &&
          filter !== "shared" &&
          s.folderId !== filter
        ) {
          return false;
        }
        if (!q) return true;
        const c = vault.containers.find((x) => x.id === s.containerId);
        return (
          s.title.toLowerCase().includes(q) ||
          s.username.toLowerCase().includes(q) ||
          s.urls.some((u) => u.toLowerCase().includes(q)) ||
          s.appProcessNames.some((p) => p.toLowerCase().includes(q)) ||
          (c?.name.toLowerCase().includes(q) ?? false)
        );
      })
      .sort((a, b) => Number(b.favorite) - Number(a.favorite) || a.title.localeCompare(b.title, "ru"));
  }, [vault, search, filter, containerUsageMap]);

  const filteredContainers = useMemo(() => {
    if (!vault) return [];
    const q = search.trim().toLowerCase();
    return vault.containers
      .filter((c) => c.kind !== "note")
      .filter((c) => {
        if (filter === "shared" && (containerUsageMap.get(c.id)?.length ?? 0) < 2) return false;
        if (!q) return true;
        const linked = containerUsageMap.get(c.id) ?? [];
        return (
          c.name.toLowerCase().includes(q) ||
          linked.some((s) => s.title.toLowerCase().includes(q) || s.username.toLowerCase().includes(q))
        );
      })
      .sort((a, b) => {
        const diff = (containerUsageMap.get(b.id)?.length ?? 0) - (containerUsageMap.get(a.id)?.length ?? 0);
        return diff !== 0 ? diff : a.name.localeCompare(b.name, "ru");
      });
  }, [vault, search, filter, containerUsageMap]);

  const auditReport = useMemo(() => (vault ? auditVault(vault) : null), [vault]);

  const createContainer = (initialPassword?: string, initialName?: string) => {
    const ts = nowIso();
    const id = newId();
    const container: SecretContainer = {
      id,
      name: initialName || "Новый общий пароль",
      kind: "password",
      password: initialPassword ?? generatePassword(DEFAULT_GEN_OPTS),
      totpSecret: "",
      notes: "",
      customFields: [],
      tags: [],
      passwordUpdatedUtc: ts,
      history: [],
      createdUtc: ts,
      updatedUtc: ts
    };
    commitVault((prev) => ({
      ...prev,
      containers: [container, ...prev.containers]
    }));
    setSubTab("containers");
    setSelectedContainerId(id);
    setRevealSecret(true);
    return id;
  };

  const createService = (containerId?: string) => {
    const ts = nowIso();
    let targetContainerId = containerId;
    const newContainers: SecretContainer[] = [];
    if (!targetContainerId) {
      targetContainerId = newId();
      newContainers.push({
        id: targetContainerId,
        name: "Новый пароль",
        kind: "password",
        password: generatePassword(DEFAULT_GEN_OPTS),
        totpSecret: "",
        notes: "",
        customFields: [],
        tags: [],
        passwordUpdatedUtc: ts,
        history: [],
        createdUtc: ts,
        updatedUtc: ts
      });
    }
    const svcId = newId();
    const svc: ServiceBinding = {
      id: svcId,
      containerId: targetContainerId,
      title: "Новый сайт или программа",
      kind: "both",
      urls: [],
      appProcessNames: [],
      windowTitlePatterns: [],
      username: "",
      totpSecretOverride: "",
      autoTypeSequence: "",
      folderId:
        filter !== "all" && filter !== "favorites" && filter !== "shared" && filter !== "desktop" ? filter : "",
      favorite: false,
      tags: [],
      notes: "",
      createdUtc: ts,
      updatedUtc: ts
    };
    commitVault((prev) => ({
      ...prev,
      containers: [...newContainers, ...prev.containers],
      services: [svc, ...prev.services]
    }));
    setSubTab("services");
    setSelectedServiceId(svcId);
    setRevealSecret(false);
  };

  const updateContainer = (id: string, patch: Partial<SecretContainer>, recordPasswordHistory = false) => {
    commitVault((prev) => {
      const ts = nowIso();
      return {
        ...prev,
        containers: prev.containers.map((c) => {
          if (c.id !== id) return c;
          const nextHistory = [...c.history];
          let pwdUpdated = c.passwordUpdatedUtc;
          if (recordPasswordHistory && patch.password !== undefined && patch.password !== c.password) {
            if (c.password) {
              nextHistory.unshift({ password: c.password, changedUtc: ts });
              if (nextHistory.length > 20) nextHistory.length = 20;
            }
            pwdUpdated = ts;
          }
          return {
            ...c,
            ...patch,
            history: nextHistory,
            passwordUpdatedUtc: pwdUpdated,
            updatedUtc: ts
          };
        })
      };
    });
  };

  const updateService = (id: string, patch: Partial<ServiceBinding>) => {
    commitVault((prev) => ({
      ...prev,
      services: prev.services.map((s) => (s.id === id ? { ...s, ...patch, updatedUtc: nowIso() } : s))
    }));
  };

  const deleteService = (id: string) => {
    commitVault((prev) => {
      const ts = nowIso();
      const target = prev.services.find((s) => s.id === id);
      const remaining = prev.services.filter((s) => s.id !== id);
      const deletedIds = { ...prev.deletedIds, [id]: ts };
      let containers = prev.containers;
      if (target) {
        const stillUsed = remaining.some((s) => s.containerId === target.containerId);
        if (!stillUsed) {
          const c = prev.containers.find((x) => x.id === target.containerId);
          if (c && c.history.length === 0 && c.customFields.length === 0) {
            containers = prev.containers.filter((x) => x.id !== target.containerId);
            deletedIds[target.containerId] = ts;
          }
        }
      }
      return { ...prev, services: remaining, containers, deletedIds };
    });
    if (selectedServiceId === id) setSelectedServiceId(null);
    notify("Удалено.");
  };

  const deleteContainer = (id: string) => {
    const linkedCount = containerUsageMap.get(id)?.length ?? 0;
    if (linkedCount > 0) {
      notify(`Сначала переключите или удалите ${linkedCount} привязанных сервисов.`);
      return;
    }
    commitVault((prev) => ({
      ...prev,
      containers: prev.containers.filter((c) => c.id !== id),
      deletedIds: { ...prev.deletedIds, [id]: nowIso() }
    }));
    if (selectedContainerId === id) setSelectedContainerId(null);
    notify("Общая связка удалена.");
  };

  const splitServiceToOwnContainer = (svc: ServiceBinding) => {
    const src = vault?.containers.find((c) => c.id === svc.containerId);
    const ts = nowIso();
    const newCId = newId();
    const cloned: SecretContainer = {
      id: newCId,
      name: svc.title || "Личный пароль",
      kind: src?.kind ?? "password",
      password: src?.password ?? "",
      totpSecret: src?.totpSecret ?? "",
      notes: "",
      customFields: [],
      tags: [...(src?.tags ?? [])],
      passwordUpdatedUtc: ts,
      history: [],
      createdUtc: ts,
      updatedUtc: ts
    };
    commitVault((prev) => ({
      ...prev,
      containers: [cloned, ...prev.containers],
      services: prev.services.map((s) => (s.id === svc.id ? { ...s, containerId: newCId, updatedUtc: ts } : s))
    }));
    notify("Создан отдельный пароль для этого сервиса.");
  };

  const mergeDuplicateContainers = (containersToMerge: SecretContainer[]) => {
    if (containersToMerge.length < 2) return;
    const primary = containersToMerge[0];
    const dropIds = new Set(containersToMerge.slice(1).map((c) => c.id));
    const ts = nowIso();
    commitVault((prev) => {
      const deletedIds = { ...prev.deletedIds };
      for (const id of dropIds) deletedIds[id] = ts;
      return {
        ...prev,
        containers: prev.containers.filter((c) => !dropIds.has(c.id)),
        services: prev.services.map((s) =>
          dropIds.has(s.containerId) ? { ...s, containerId: primary.id, updatedUtc: ts } : s
        ),
        deletedIds
      };
    });
    notify(`Объединено в один общий пароль: «${primary.name}».`);
  };

  const handleCreateFolder = () => {
    const name = newFolderName.trim();
    if (!name) return;
    const id = newId();
    commitVault((prev) => ({
      ...prev,
      folders: [...prev.folders, { id, name, updatedUtc: nowIso() }]
    }));
    setNewFolderName("");
    setFilter(id);
    notify(`Папка «${name}» создана.`);
  };

  const handleImportCsv = () => {
    if (!vault || !importCsvText.trim()) return;
    const { next, importedServices, createdContainers } = importCsvIntoVault(
      importCsvText,
      vault,
      importGroupDuplicates
    );
    if (importedServices === 0) {
      notify("Не удалось найти записи в CSV.");
      return;
    }
    commitVault(() => next);
    setImportCsvText("");
    setSettingsOpen(false);
    notify(`Импортировано: ${importedServices} серв., создано связок: ${createdContainers}.`);
  };

  const handleExportCsv = () => {
    if (!vault) return;
    const csv = exportVaultAsCsv(vault);
    const blob = new Blob([csv], { type: "text/csv;charset=utf-8" });
    const url = URL.createObjectURL(blob);
    const a = document.createElement("a");
    a.href = url;
    a.download = `auracloud-passwords-${new Date().toISOString().slice(0, 10)}.csv`;
    a.click();
    URL.revokeObjectURL(url);
  };

  const handleExportEncrypted = async () => {
    if (!vault || !masterPass) return;
    const env = await encryptEnvelopeJson(vault, masterPass);
    const blob = new Blob([JSON.stringify(env, null, 2)], { type: "application/json" });
    const url = URL.createObjectURL(blob);
    const a = document.createElement("a");
    a.href = url;
    a.download = `auracloud-vault-${new Date().toISOString().slice(0, 10)}.auravault.json`;
    a.click();
    URL.revokeObjectURL(url);
  };

  if (loading) {
    return <div className="empty-state">Загрузка сейфа...</div>;
  }

  // --- Locked / First-time Setup Screen ---
  if (!vault || !masterPass) {
    return (
      <div style={{ display: "flex", justifyContent: "center", padding: "32px 0" }}>
        <form className="auth-card" style={{ maxWidth: 440 }} onSubmit={handleUnlockOrCreate}>
          <div style={{ display: "flex", alignItems: "center", gap: 12, marginBottom: 14 }}>
            <span className="brand-icon" style={{ width: 40, height: 40 }}>
              <KeyRound size={20} strokeWidth={1.75} />
            </span>
            <div>
              <h2 style={{ margin: 0, fontSize: 18, fontWeight: 600 }}>
                {hasRemoteVault ? "Открыть сейф паролей" : "Создать сейф паролей"}
              </h2>
              <div style={{ fontSize: 12.5, color: "var(--text-secondary)" }}>
                Зашифрованное хранилище AuraCloud
              </div>
            </div>
          </div>

          <p style={{ margin: "0 0 18px", fontSize: 13, color: "var(--text-secondary)" }}>
            {hasRemoteVault
              ? "Введите мастер-пароль один раз — ключ сохранится на этом устройстве."
              : "Придумайте мастер-пароль один раз. Все пароли шифруются локально перед отправкой на сервер."}
          </p>

          {!hasWebCrypto && (
            <div className="alert alert-danger" style={{ marginBottom: 16 }}>
              <div>
                <strong>Откройте портал по HTTPS</strong> для работы клиентского шифрования.
                {publicWebUrl && (
                  <div style={{ marginTop: 8 }}>
                    <a className="btn btn-primary btn-sm" href={publicWebUrl}>
                      Перейти на HTTPS
                    </a>
                  </div>
                )}
              </div>
            </div>
          )}

          {unlockError && (
            <div className="alert alert-danger" style={{ marginBottom: 14 }}>
              {unlockError}
            </div>
          )}

          <div style={{ display: "flex", flexDirection: "column", gap: 12 }}>
            <div className="field-group">
              <label className="field-label" htmlFor="vault-master-pass">
                Мастер-пароль
              </label>
              <input
                id="vault-master-pass"
                className="input"
                type="password"
                autoFocus
                disabled={!hasWebCrypto}
                value={unlockInput}
                onChange={(e) => setUnlockInput(e.target.value)}
                placeholder="Введите мастер-пароль"
              />
            </div>

            {!hasRemoteVault && (
              <div className="field-group">
                <label className="field-label" htmlFor="vault-master-confirm">
                  Повторите мастер-пароль
                </label>
                <input
                  id="vault-master-confirm"
                  className="input"
                  type="password"
                  disabled={!hasWebCrypto}
                  value={unlockConfirm}
                  onChange={(e) => setUnlockConfirm(e.target.value)}
                  placeholder="Подтверждение"
                />
              </div>
            )}

            <label style={{ display: "flex", alignItems: "center", gap: 8, fontSize: 13, color: "var(--text-secondary)", cursor: "pointer" }}>
              <input
                type="checkbox"
                checked={rememberDevice}
                onChange={(e) => setRememberDevice(e.target.checked)}
              />
              <span>Запомнить на этом устройстве</span>
            </label>

            <button
              className="btn btn-primary"
              type="submit"
              disabled={!hasWebCrypto || unlockBusy}
              style={{ marginTop: 4 }}
            >
              {unlockBusy ? "Расшифровка..." : hasRemoteVault ? "Открыть сейф" : "Создать сейф"}
            </button>

            {hasRemoteVault && (
              <button
                type="button"
                className="btn btn-sm"
                style={{ alignSelf: "center", marginTop: 4, border: "none", background: "transparent", color: "var(--text-muted)" }}
                onClick={() => void handleResetVault()}
              >
                Забыли мастер-пароль? Сбросить сейф
              </button>
            )}
          </div>
        </form>
      </div>
    );
  }

  const auditIssueCount =
    (auditReport?.weakContainers.length ?? 0) + (auditReport?.duplicateGroups.length ?? 0);

  return (
    <div className="vault-root">
      {/* Clean 1-row Adaptive Toolbar */}
      <div className="vault-toolbar">
        <div className="vault-search-wrap">
          <Search size={15} className="vault-search-icon" />
          <input
            className="input vault-search-input"
            value={search}
            onChange={(e) => setSearch(e.target.value)}
            placeholder="Поиск по названию, логину, сайту..."
          />
        </div>

        {(subTab === "services" || subTab === "containers") && (
          <select
            className="input vault-filter-select"
            aria-label="Фильтр"
            value={filter}
            onChange={(e) => setFilter(e.target.value)}
          >
            <option value="all">Все записи</option>
            {subTab === "services" && <option value="favorites">Избранные</option>}
            <option value="shared">Общие пароли (2+)</option>
            {subTab === "services" && <option value="desktop">Программы ПК</option>}
            {subTab === "services" &&
              vault.folders.map((f) => (
                <option key={f.id} value={f.id}>
                  Папка: {f.name}
                </option>
              ))}
          </select>
        )}

        <div className="vault-actions-row">
          <button
            className="btn btn-primary btn-sm"
            onClick={() => (subTab === "containers" ? createContainer() : createService())}
          >
            <Plus size={15} />
            <span>{subTab === "containers" ? "Новая связка" : "Добавить"}</span>
          </button>
          <button
            className="btn btn-icon btn-sm"
            onClick={() => void handleSyncPull()}
            disabled={syncing}
            title={lastSyncIso ? `Синхронизация (#${revision} • ${formatDate(lastSyncIso)})` : "Синхронизировать"}
          >
            <RefreshCw size={15} className={syncing ? "spin" : ""} />
          </button>
          <button
            className="btn btn-icon btn-sm"
            onClick={() => setSettingsOpen(true)}
            title="Настройки сейфа и смена мастер-пароля"
          >
            <Settings size={15} />
          </button>
        </div>
      </div>

      {/* 4 Simple Tabs */}
      <div className="vault-tabs-bar">
        <div className="vault-tabs">
          <button
            className={`vault-tab ${subTab === "services" ? "active" : ""}`}
            onClick={() => {
              setSubTab("services");
              setSelectedContainerId(null);
            }}
          >
            <Globe size={15} />
            <span>Пароли</span>
            <span className="vault-count tabular">{vault.services.length}</span>
          </button>
          <button
            className={`vault-tab ${subTab === "containers" ? "active" : ""}`}
            onClick={() => {
              setSubTab("containers");
              setSelectedServiceId(null);
            }}
          >
            <Layers size={15} />
            <span>Общие связки</span>
            <span className="vault-count tabular">
              {vault.containers.filter((c) => c.kind !== "note").length}
            </span>
          </button>
          <button
            className={`vault-tab ${subTab === "cards" ? "active" : ""}`}
            onClick={() => setSubTab("cards")}
          >
            <CreditCard size={15} />
            <span>Карты и заметки</span>
            <span className="vault-count tabular">
              {vault.cards.length + vault.containers.filter((c) => c.kind === "note").length}
            </span>
          </button>
          <button
            className={`vault-tab ${subTab === "security" ? "active" : ""}`}
            onClick={() => setSubTab("security")}
          >
            <ShieldCheck size={15} />
            <span>Проверка и генератор</span>
            {auditIssueCount > 0 && (
              <span className="vault-count vault-count-warn tabular">{auditIssueCount}</span>
            )}
          </button>
        </div>
      </div>

      {/* TAB 1: PASSWORDS (SERVICES) */}
      {subTab === "services" && (
        <div className={`vault-split ${selectedService ? "has-detail" : ""}`}>
          <div className="vault-list-pane card">
            {filteredServices.length === 0 ? (
              <div className="empty-state">
                <p style={{ margin: "0 0 12px" }}>
                  {vault.services.length === 0
                    ? "Здесь пока пусто. Добавьте первый сайт или программу, либо импортируйте пароли в настройках."
                    : "По запросу ничего не найдено."}
                </p>
                {vault.services.length === 0 && (
                  <div style={{ display: "flex", gap: 8, justifyContent: "center" }}>
                    <button className="btn btn-primary btn-sm" onClick={() => createService()}>
                      <Plus size={15} />
                      <span>Добавить пароль</span>
                    </button>
                    <button className="btn btn-sm" onClick={() => setSettingsOpen(true)}>
                      <Upload size={15} />
                      <span>Импорт CSV</span>
                    </button>
                  </div>
                )}
              </div>
            ) : (
              <div className="vault-rows">
                {filteredServices.map((svc) => {
                  const cont = vault.containers.find((c) => c.id === svc.containerId);
                  const sharedCount = containerUsageMap.get(svc.containerId)?.length ?? 0;
                  const totpSec = svc.totpSecretOverride || cont?.totpSecret || "";
                  const totp = totpSec ? totpCache[totpSec] : undefined;
                  const active = selectedServiceId === svc.id;
                  const domain = svc.urls[0] ? extractDomain(svc.urls[0]) : svc.appProcessNames[0] ?? "";

                  return (
                    <div
                      key={svc.id}
                      className={`vault-row ${active ? "active" : ""}`}
                      onClick={() => {
                        setSelectedServiceId(svc.id);
                        setRevealSecret(false);
                      }}
                    >
                      <div className="vault-row-icon">
                        {svc.kind === "desktop" ? (
                          <Monitor size={17} strokeWidth={1.75} />
                        ) : (
                          <Globe size={17} strokeWidth={1.75} />
                        )}
                      </div>

                      <div className="vault-row-main">
                        <div className="vault-row-title">
                          <span>{svc.title}</span>
                          {svc.favorite && <Star size={13} className="vault-star" fill="currentColor" />}
                          {sharedCount > 1 && (
                            <span className="pill pill-accent" title={`Общий пароль: ${cont?.name ?? ""}`}>
                              <Link2 size={11} />
                              <span>Общий · {sharedCount}</span>
                            </span>
                          )}
                        </div>
                        <div className="vault-row-sub">
                          <span>{svc.username || "Без логина"}</span>
                          {domain && <span className="vault-dot">•</span>}
                          {domain && <span className="mono">{domain}</span>}
                        </div>
                      </div>

                      <div className="vault-row-actions" onClick={(e) => e.stopPropagation()}>
                        {totp && (
                          <button
                            className="btn btn-sm vault-totp-btn tabular"
                            onClick={() => void copySecret(totp.code, "Код 2FA", `totp_${svc.id}`)}
                            title={`Скопировать код 2FA (${totp.remainingSec} с)`}
                          >
                            <span>{totp.code}</span>
                            <span className="vault-totp-sec">{totp.remainingSec}с</span>
                          </button>
                        )}
                        <button
                          className="btn btn-icon btn-sm"
                          onClick={() => void copySecret(svc.username, "Логин", `u_${svc.id}`)}
                          title="Копировать логин"
                          disabled={!svc.username}
                        >
                          {copiedKey === `u_${svc.id}` ? <Check size={14} /> : <Copy size={14} />}
                        </button>
                        <button
                          className="btn btn-icon btn-sm"
                          onClick={() => void copySecret(cont?.password ?? "", "Пароль", `p_${svc.id}`, true)}
                          title="Копировать пароль"
                          disabled={!cont?.password}
                        >
                          {copiedKey === `p_${svc.id}` ? <Check size={14} /> : <KeyRound size={14} />}
                        </button>
                      </div>
                    </div>
                  );
                })}
              </div>
            )}
          </div>

          {selectedService && (
            <ServiceInspector
              service={selectedService}
              vault={vault}
              containerUsageMap={containerUsageMap}
              revealSecret={revealSecret}
              onToggleReveal={() => setRevealSecret((v) => !v)}
              totpCache={totpCache}
              onBack={() => setSelectedServiceId(null)}
              onCopy={copySecret}
              onUpdateService={(patch) => updateService(selectedService.id, patch)}
              onDeleteService={() => deleteService(selectedService.id)}
              onUpdateContainerPassword={(cId, newPwd) => updateContainer(cId, { password: newPwd }, true)}
              onSplitContainer={() => splitServiceToOwnContainer(selectedService)}
              onOpenContainer={(cId) => {
                setSubTab("containers");
                setSelectedContainerId(cId);
              }}
            />
          )}
        </div>
      )}

      {/* TAB 2: SHARED PASSWORD CONTAINERS */}
      {subTab === "containers" && (
        <div className={`vault-split ${selectedContainer ? "has-detail" : ""}`}>
          <div className="vault-list-pane card">
            {filteredContainers.length === 0 ? (
              <div className="empty-state">
                <p style={{ margin: "0 0 12px" }}>
                  Создайте общую связку, чтобы несколько сервисов использовали один пароль и обновлялись одновременно.
                </p>
                <button className="btn btn-primary btn-sm" onClick={() => createContainer()}>
                  <Plus size={15} />
                  <span>Создать общую связку</span>
                </button>
              </div>
            ) : (
              <div className="vault-rows">
                {filteredContainers.map((c) => {
                  const linked = containerUsageMap.get(c.id) ?? [];
                  const strength = evaluatePasswordStrength(c.password);
                  const totp = c.totpSecret ? totpCache[c.totpSecret] : undefined;
                  const active = selectedContainerId === c.id;

                  return (
                    <div
                      key={c.id}
                      className={`vault-row ${active ? "active" : ""}`}
                      onClick={() => {
                        setSelectedContainerId(c.id);
                        setRevealSecret(false);
                      }}
                    >
                      <div className="vault-row-icon">
                        <Layers size={17} strokeWidth={1.75} />
                      </div>
                      <div className="vault-row-main">
                        <div className="vault-row-title">
                          <span>{c.name}</span>
                          <span className={`pill pill-${strength.tone}`}>{strength.label}</span>
                          <span className="pill">
                            <Link2 size={11} />
                            <span>{linked.length}</span>
                          </span>
                        </div>
                        <div className="vault-row-sub">
                          {linked.length > 0
                            ? linked.slice(0, 4).map((s) => s.title).join(", ") +
                              (linked.length > 4 ? ` и ещё ${linked.length - 4}` : "")
                            : "Нет привязанных сервисов"}
                        </div>
                      </div>
                      <div className="vault-row-actions" onClick={(e) => e.stopPropagation()}>
                        {totp && (
                          <button
                            className="btn btn-sm vault-totp-btn tabular"
                            onClick={() => void copySecret(totp.code, "Код 2FA", `ctotp_${c.id}`)}
                          >
                            <span>{totp.code}</span>
                            <span className="vault-totp-sec">{totp.remainingSec}с</span>
                          </button>
                        )}
                        <button
                          className="btn btn-icon btn-sm"
                          onClick={() => void copySecret(c.password, "Пароль", `cp_${c.id}`, true)}
                          title="Копировать пароль"
                        >
                          {copiedKey === `cp_${c.id}` ? <Check size={14} /> : <Copy size={14} />}
                        </button>
                      </div>
                    </div>
                  );
                })}
              </div>
            )}
          </div>

          {selectedContainer && (
            <ContainerInspector
              container={selectedContainer}
              vault={vault}
              linkedServices={containerUsageMap.get(selectedContainer.id) ?? []}
              revealSecret={revealSecret}
              onToggleReveal={() => setRevealSecret((v) => !v)}
              totp={selectedContainer.totpSecret ? totpCache[selectedContainer.totpSecret] : undefined}
              onBack={() => setSelectedContainerId(null)}
              onCopy={copySecret}
              onUpdate={(patch, recordHist) => updateContainer(selectedContainer.id, patch, recordHist)}
              onDelete={() => deleteContainer(selectedContainer.id)}
              onAttachNewService={() => createService(selectedContainer.id)}
              onAttachExistingService={(svcId) => updateService(svcId, { containerId: selectedContainer.id })}
              onSelectService={(svcId) => {
                setSubTab("services");
                setSelectedServiceId(svcId);
              }}
            />
          )}
        </div>
      )}

      {/* TAB 3: CARDS & NOTES */}
      {subTab === "cards" && (
        <CardsAndNotesView
          vault={vault}
          editingCardId={editingCardId}
          setEditingCardId={setEditingCardId}
          onAddCard={() => {
            const id = newId();
            const card: VaultCardEntry = {
              id,
              label: "Новая карта",
              cardholderName: "",
              cardNumber: "",
              expMonth: 1,
              expYear: new Date().getFullYear() + 3,
              brand: "",
              notes: "",
              updatedUtc: nowIso()
            };
            commitVault((prev) => ({ ...prev, cards: [card, ...prev.cards] }));
            setEditingCardId(id);
          }}
          onUpdateCard={(id, patch) =>
            commitVault((prev) => ({
              ...prev,
              cards: prev.cards.map((c) => (c.id === id ? { ...c, ...patch, updatedUtc: nowIso() } : c))
            }))
          }
          onDeleteCard={(id) =>
            commitVault((prev) => ({
              ...prev,
              cards: prev.cards.filter((c) => c.id !== id),
              deletedIds: { ...prev.deletedIds, [id]: nowIso() }
            }))
          }
          onAddNote={() => {
            const ts = nowIso();
            const id = newId();
            const note: SecretContainer = {
              id,
              name: "Защищённая заметка",
              kind: "note",
              password: "",
              totpSecret: "",
              notes: "",
              customFields: [],
              tags: [],
              passwordUpdatedUtc: ts,
              history: [],
              createdUtc: ts,
              updatedUtc: ts
            };
            commitVault((prev) => ({ ...prev, containers: [note, ...prev.containers] }));
            setSubTab("containers");
            setSelectedContainerId(id);
          }}
          onOpenContainer={(id) => {
            setSubTab("containers");
            setSelectedContainerId(id);
          }}
          onCopy={copySecret}
        />
      )}

      {/* TAB 4: SECURITY AUDIT & GENERATOR */}
      {subTab === "security" && auditReport && (
        <div className="vault-security-grid">
          <div className="card" style={{ padding: 20 }}>
            <h2 style={{ margin: "0 0 12px", fontSize: 16 }}>Генератор пароля</h2>
            <div className="gen-preview">
              <span className="mono" style={{ fontSize: 15, wordBreak: "break-all" }}>
                {generatedPwd}
              </span>
              <div style={{ display: "flex", gap: 6, flexShrink: 0 }}>
                <button
                  className="btn btn-icon btn-sm"
                  onClick={() => setGeneratedPwd(generatePassword(genOpts))}
                  title="Обновить"
                >
                  <RefreshCw size={15} />
                </button>
                <button
                  className="btn btn-primary btn-sm"
                  onClick={() => void copySecret(generatedPwd, "Пароль", "gen_copy")}
                >
                  <Copy size={14} />
                  <span>Копировать</span>
                </button>
              </div>
            </div>

            {(() => {
              const st = evaluatePasswordStrength(generatedPwd);
              return (
                <div style={{ display: "flex", alignItems: "center", gap: 10, margin: "10px 0 14px" }}>
                  <span className={`pill pill-${st.tone}`}>{st.label}</span>
                  <span className="tabular" style={{ fontSize: 12.5, color: "var(--text-secondary)" }}>
                    {st.entropyBits} бит
                  </span>
                </div>
              );
            })()}

            <label className="field-group" style={{ marginBottom: 12 }}>
              <span className="field-label">Длина: {genOpts.length}</span>
              <input
                type="range"
                min={8}
                max={48}
                value={genOpts.length}
                onChange={(e) => {
                  const next = { ...genOpts, length: Number(e.target.value) };
                  setGenOpts(next);
                  setGeneratedPwd(generatePassword(next));
                }}
              />
            </label>

            <div style={{ display: "flex", flexWrap: "wrap", gap: 12, marginBottom: 14 }}>
              {(
                [
                  ["upper", "A–Z"],
                  ["lower", "a–z"],
                  ["digits", "0–9"],
                  ["symbols", "!@#%"]
                ] as const
              ).map(([k, label]) => (
                <label key={k} style={{ display: "flex", alignItems: "center", gap: 6, fontSize: 13 }}>
                  <input
                    type="checkbox"
                    checked={genOpts[k]}
                    onChange={(e) => {
                      const next = { ...genOpts, [k]: e.target.checked };
                      setGenOpts(next);
                      setGeneratedPwd(generatePassword(next));
                    }}
                  />
                  <span>{label}</span>
                </label>
              ))}
            </div>

            <button
              className="btn btn-sm"
              onClick={() => createContainer(generatedPwd, "Новый пароль из генератора")}
            >
              <Plus size={14} />
              <span>Сохранить как связку</span>
            </button>
          </div>

          <div style={{ display: "flex", flexDirection: "column", gap: 14 }}>
            <div className="audit-summary-grid">
              <div className="card audit-stat">
                <span className="audit-stat-label">Слабые</span>
                <span className="audit-stat-val tabular">{auditReport.weakContainers.length}</span>
              </div>
              <div className="card audit-stat">
                <span className="audit-stat-label">Дубликаты</span>
                <span className="audit-stat-val tabular">{auditReport.duplicateGroups.length}</span>
              </div>
              <div className="card audit-stat">
                <span className="audit-stat-label">Старые &gt;180д</span>
                <span className="audit-stat-val tabular">{auditReport.staleContainers.length}</span>
              </div>
              <div className="card audit-stat">
                <span className="audit-stat-label">Без 2FA</span>
                <span className="audit-stat-val tabular">{auditReport.servicesWithoutTotp.length}</span>
              </div>
            </div>

            {auditReport.duplicateGroups.length > 0 && (
              <div className="card" style={{ padding: 18 }}>
                <h2 style={{ margin: "0 0 8px", fontSize: 15 }}>Дубликаты паролей</h2>
                <div style={{ display: "flex", flexDirection: "column", gap: 8 }}>
                  {auditReport.duplicateGroups.map((g, i) => (
                    <div key={i} className="audit-group-row">
                      <span style={{ fontSize: 13 }}>{g.containers.map((c) => c.name).join(" • ")}</span>
                      <button className="btn btn-primary btn-sm" onClick={() => mergeDuplicateContainers(g.containers)}>
                        <GitMerge size={14} />
                        <span>Объединить</span>
                      </button>
                    </div>
                  ))}
                </div>
              </div>
            )}

            {auditReport.weakContainers.length > 0 && (
              <div className="card" style={{ padding: 18 }}>
                <h2 style={{ margin: "0 0 8px", fontSize: 15 }}>Слабые пароли</h2>
                <div style={{ display: "flex", flexDirection: "column", gap: 8 }}>
                  {auditReport.weakContainers.map((c) => (
                    <div key={c.id} className="audit-group-row">
                      <span style={{ fontWeight: 500 }}>{c.name}</span>
                      <button
                        className="btn btn-sm"
                        onClick={() => {
                          setSubTab("containers");
                          setSelectedContainerId(c.id);
                        }}
                      >
                        Усилить
                      </button>
                    </div>
                  ))}
                </div>
              </div>
            )}
          </div>
        </div>
      )}

      {/* SETTINGS MODAL: Change Master Password + Folders + Import/Export + Lock/Reset */}
      {settingsOpen && (
        <div
          className="modal-backdrop"
          role="dialog"
          aria-modal="true"
          onClick={() => setSettingsOpen(false)}
        >
          <div className="modal-box" style={{ maxWidth: 560 }} onClick={(e) => e.stopPropagation()}>
            <div className="modal-head">
              <h2 style={{ margin: 0, fontSize: 16 }}>Настройки сейфа</h2>
              <button className="btn btn-icon btn-sm" onClick={() => setSettingsOpen(false)}>
                ✕
              </button>
            </div>

            <div className="modal-body" style={{ display: "flex", flexDirection: "column", gap: 18 }}>
              {/* Change Master Password */}
              <form onSubmit={handleChangeMasterPassword} style={{ display: "flex", flexDirection: "column", gap: 10 }}>
                <div style={{ fontWeight: 600 }}>Сменить мастер-пароль на сервере</div>
                <input
                  className="input"
                  type="password"
                  placeholder="Текущий мастер-пароль"
                  value={curMasterInput}
                  onChange={(e) => setCurMasterInput(e.target.value)}
                />
                <div className="vault-two-col">
                  <input
                    className="input"
                    type="password"
                    placeholder="Новый мастер-пароль"
                    value={newMasterInput}
                    onChange={(e) => setNewMasterInput(e.target.value)}
                  />
                  <input
                    className="input"
                    type="password"
                    placeholder="Повторите новый"
                    value={newMasterConfirm}
                    onChange={(e) => setNewMasterConfirm(e.target.value)}
                  />
                </div>
                <div>
                  <button className="btn btn-primary btn-sm" type="submit" disabled={changeMasterBusy}>
                    {changeMasterBusy ? "Перешифровка..." : "Сменить мастер-пароль"}
                  </button>
                </div>
              </form>

              {/* Folders */}
              <div style={{ borderTop: "1px solid var(--border-subtle)", paddingTop: 14 }}>
                <div style={{ fontWeight: 600, marginBottom: 8 }}>Новая папка</div>
                <div style={{ display: "flex", gap: 8 }}>
                  <input
                    className="input"
                    style={{ flex: 1 }}
                    placeholder="Например: Работа, Банки, Игры"
                    value={newFolderName}
                    onChange={(e) => setNewFolderName(e.target.value)}
                  />
                  <button className="btn btn-sm" onClick={handleCreateFolder}>
                    <FolderPlus size={14} />
                    <span>Создать</span>
                  </button>
                </div>
              </div>

              {/* Import / Export */}
              <div style={{ borderTop: "1px solid var(--border-subtle)", paddingTop: 14 }}>
                <div style={{ fontWeight: 600, marginBottom: 8 }}>Импорт и экспорт</div>
                <input
                  ref={fileInputRef}
                  type="file"
                  accept=".csv,text/csv"
                  style={{ display: "none" }}
                  onChange={async (e) => {
                    const f = e.target.files?.[0];
                    if (f) setImportCsvText(await f.text());
                  }}
                />
                <div style={{ display: "flex", gap: 8, flexWrap: "wrap", marginBottom: 10 }}>
                  <button className="btn btn-sm" onClick={() => fileInputRef.current?.click()}>
                    <Upload size={14} />
                    <span>Импорт CSV (Chrome/Edge/Bitwarden)</span>
                  </button>
                  <button className="btn btn-sm" onClick={handleExportCsv}>
                    <Download size={14} />
                    <span>Экспорт CSV</span>
                  </button>
                  <button className="btn btn-sm" onClick={() => void handleExportEncrypted()}>
                    <Download size={14} />
                    <span>Бэкап .auravault</span>
                  </button>
                </div>
                {importCsvText.trim().length > 0 && (
                  <div style={{ display: "flex", flexDirection: "column", gap: 8 }}>
                    <label style={{ display: "flex", alignItems: "center", gap: 8, fontSize: 13 }}>
                      <input
                        type="checkbox"
                        checked={importGroupDuplicates}
                        onChange={(e) => setImportGroupDuplicates(e.target.checked)}
                      />
                      <span>Объединять одинаковые пароли в общие связки</span>
                    </label>
                    <button className="btn btn-primary btn-sm" onClick={handleImportCsv}>
                      Выполнить импорт CSV
                    </button>
                  </div>
                )}
              </div>

              {/* Lock & Reset */}
              <div style={{ borderTop: "1px solid var(--border-subtle)", paddingTop: 14, display: "flex", justifyContent: "space-between", flexWrap: "wrap", gap: 8 }}>
                <button className="btn btn-sm" onClick={handleLock}>
                  <Lock size={14} />
                  <span>Заблокировать на этом устройстве</span>
                </button>
                <button className="btn btn-sm" style={{ color: "var(--danger)" }} onClick={() => void handleResetVault()}>
                  Сбросить сейф на сервере
                </button>
              </div>
            </div>
          </div>
        </div>
      )}
    </div>
  );
}

// --- Simplified Service Inspector ---
function ServiceInspector({
  service,
  vault,
  containerUsageMap,
  revealSecret,
  onToggleReveal,
  totpCache,
  onBack,
  onCopy,
  onUpdateService,
  onDeleteService,
  onUpdateContainerPassword,
  onSplitContainer,
  onOpenContainer
}: {
  service: ServiceBinding;
  vault: VaultDocument;
  containerUsageMap: Map<string, ServiceBinding[]>;
  revealSecret: boolean;
  onToggleReveal: () => void;
  totpCache: Record<string, { code: string; remainingSec: number }>;
  onBack: () => void;
  onCopy: (val: string, label: string, key: string, autoClear?: boolean) => Promise<void>;
  onUpdateService: (patch: Partial<ServiceBinding>) => void;
  onDeleteService: () => void;
  onUpdateContainerPassword: (containerId: string, newPwd: string) => void;
  onSplitContainer: () => void;
  onOpenContainer: (containerId: string) => void;
}) {
  const container = vault.containers.find((c) => c.id === service.containerId);
  const siblings = (containerUsageMap.get(service.containerId) ?? []).filter((s) => s.id !== service.id);
  const [draftPwd, setDraftPwd] = useState(container?.password ?? "");

  useEffect(() => {
    setDraftPwd(container?.password ?? "");
  }, [container?.id, container?.password]);

  const totpSec = service.totpSecretOverride || container?.totpSecret || "";
  const totp = totpSec ? totpCache[totpSec] : undefined;
  const strength = evaluatePasswordStrength(container?.password ?? "");

  return (
    <div className="vault-detail-pane card">
      <div className="vault-detail-head">
        <button className="btn btn-icon btn-sm vault-back-btn" onClick={onBack} title="Назад к списку">
          <ArrowLeft size={15} />
        </button>
        <div style={{ flex: 1, minWidth: 0 }}>
          <input
            className="vault-title-input"
            value={service.title}
            onChange={(e) => onUpdateService({ title: e.target.value })}
            placeholder="Название сервиса"
          />
        </div>
        <button
          className="btn btn-icon btn-sm"
          onClick={() => onUpdateService({ favorite: !service.favorite })}
          title={service.favorite ? "Убрать из избранного" : "В избранное"}
        >
          <Star size={15} fill={service.favorite ? "currentColor" : "none"} />
        </button>
        <button className="btn btn-icon btn-sm" onClick={onDeleteService} title="Удалить">
          <Trash2 size={15} />
        </button>
      </div>

      {/* Primary fields */}
      <div className="vault-section">
        <div className="field-group">
          <label className="field-label">Логин / Email</label>
          <div className="vault-input-row">
            <input
              className="input"
              value={service.username}
              onChange={(e) => onUpdateService({ username: e.target.value })}
              placeholder="user@example.com"
            />
            <button
              className="btn btn-icon"
              onClick={() => void onCopy(service.username, "Логин", "det_user")}
              title="Копировать логин"
            >
              <Copy size={15} />
            </button>
          </div>
        </div>

        <div className="vault-container-box">
          <div className="vault-container-box-head">
            <span style={{ fontWeight: 600, fontSize: 13 }}>
              {siblings.length > 0 ? `Общий пароль: ${container?.name ?? ""}` : "Пароль"}
            </span>
            {container && siblings.length > 0 && (
              <button className="btn btn-sm" onClick={() => onOpenContainer(container.id)}>
                Все {siblings.length + 1} серв.
              </button>
            )}
          </div>

          {siblings.length > 0 && (
            <div className="vault-shared-notice">
              <AlertTriangle size={14} style={{ flexShrink: 0 }} />
              <span>
                Также используется в: {siblings.slice(0, 3).map((s) => s.title).join(", ")}
                {siblings.length > 3 ? ` и ещё ${siblings.length - 3}` : ""}. Смена обновит пароль везде.
              </span>
            </div>
          )}

          {container && (
            <>
              <div className="vault-input-row" style={{ marginTop: 8 }}>
                <input
                  className="input mono"
                  type={revealSecret ? "text" : "password"}
                  value={draftPwd}
                  onChange={(e) => setDraftPwd(e.target.value)}
                />
                <button className="btn btn-icon" onClick={onToggleReveal} title="Показать/скрыть">
                  {revealSecret ? <EyeOff size={15} /> : <Eye size={15} />}
                </button>
                <button
                  className="btn btn-icon"
                  onClick={() => setDraftPwd(generatePassword(DEFAULT_GEN_OPTS))}
                  title="Сгенерировать"
                >
                  <Wand2 size={15} />
                </button>
                <button
                  className="btn btn-icon"
                  onClick={() => void onCopy(container.password, "Пароль", "det_pwd", true)}
                  title="Копировать"
                >
                  <Copy size={15} />
                </button>
              </div>

              <div style={{ display: "flex", alignItems: "center", justifyContent: "space-between", marginTop: 8, gap: 8, flexWrap: "wrap" }}>
                <span className={`pill pill-${strength.tone}`}>{strength.label}</span>
                {draftPwd !== container.password && (
                  <button
                    className="btn btn-primary btn-sm"
                    onClick={() => onUpdateContainerPassword(container.id, draftPwd)}
                  >
                    Сохранить пароль{siblings.length > 0 ? ` (${siblings.length + 1})` : ""}
                  </button>
                )}
              </div>
            </>
          )}

          <div className="vault-container-switch-row">
            <select
              className="input"
              style={{ flex: 1, height: 32, fontSize: 12.5 }}
              value={service.containerId}
              onChange={(e) => onUpdateService({ containerId: e.target.value })}
            >
              {vault.containers
                .filter((c) => c.kind !== "note")
                .map((c) => (
                  <option key={c.id} value={c.id}>
                    Связка: {c.name} ({containerUsageMap.get(c.id)?.length ?? 0})
                  </option>
                ))}
            </select>
            {siblings.length > 0 && (
              <button className="btn btn-sm" onClick={onSplitContainer} title="Отвязать в личный пароль">
                <Unlink size={14} />
                <span>Отделить</span>
              </button>
            )}
          </div>
        </div>

        <div className="field-group">
          <label className="field-label">Адрес сайта (URL)</label>
          <input
            className="input mono"
            value={service.urls.join(", ")}
            onChange={(e) =>
              onUpdateService({
                urls: e.target.value.split(",").map((x) => x.trim()).filter(Boolean)
              })
            }
            placeholder="https://github.com"
          />
        </div>

        {totp && (
          <div className="vault-totp-card">
            <div>
              <div style={{ fontSize: 11.5, color: "var(--text-secondary)" }}>Код 2FA</div>
              <div className="mono tabular" style={{ fontSize: 20, fontWeight: 700, letterSpacing: "0.08em" }}>
                {totp.code}
              </div>
            </div>
            <button className="btn btn-sm" onClick={() => void onCopy(totp.code, "Код 2FA", "det_totp")}>
              {totp.remainingSec}с • Копировать
            </button>
          </div>
        )}
      </div>

      {/* Collapsible Advanced Settings */}
      <details className="vault-advanced-details">
        <summary className="vault-advanced-summary">
          <ChevronDown size={15} />
          <span>Дополнительно (программы ПК, 2FA, папка, заметка)</span>
        </summary>
        <div className="vault-section" style={{ marginTop: 12 }}>
          <div className="vault-two-col">
            <div className="field-group">
              <label className="field-label">Тип</label>
              <select
                className="input"
                value={service.kind}
                onChange={(e) => onUpdateService({ kind: e.target.value as ServiceKind })}
              >
                <option value="both">Сайт и ПК</option>
                <option value="web">Только сайт</option>
                <option value="desktop">Только программа ПК</option>
              </select>
            </div>
            <div className="field-group">
              <label className="field-label">Папка</label>
              <select
                className="input"
                value={service.folderId}
                onChange={(e) => onUpdateService({ folderId: e.target.value })}
              >
                <option value="">Без папки</option>
                {vault.folders.map((f) => (
                  <option key={f.id} value={f.id}>{f.name}</option>
                ))}
              </select>
            </div>
          </div>

          <div className="field-group">
            <label className="field-label">Процесс ПК (.exe)</label>
            <input
              className="input mono"
              value={service.appProcessNames.join(", ")}
              onChange={(e) =>
                onUpdateService({
                  appProcessNames: e.target.value.split(",").map((x) => x.trim()).filter(Boolean)
                })
              }
              placeholder="steam.exe, mstsc.exe"
            />
          </div>

          <div className="field-group">
            <label className="field-label">Секрет 2FA (Base32 / otpauth://)</label>
            <input
              className="input mono"
              value={service.totpSecretOverride}
              onChange={(e) => onUpdateService({ totpSecretOverride: e.target.value })}
            />
          </div>

          <div className="field-group">
            <label className="field-label">Шаблон Auto-Type</label>
            <input
              className="input mono"
              value={service.autoTypeSequence}
              onChange={(e) => onUpdateService({ autoTypeSequence: e.target.value })}
              placeholder="{USERNAME}{TAB}{PASSWORD}{ENTER}"
            />
          </div>

          <div className="field-group">
            <label className="field-label">Заметка</label>
            <textarea
              className="input"
              rows={2}
              value={service.notes}
              onChange={(e) => onUpdateService({ notes: e.target.value })}
            />
          </div>
        </div>
      </details>
    </div>
  );
}

// --- Simplified Container Inspector ---
function ContainerInspector({
  container,
  vault,
  linkedServices,
  revealSecret,
  onToggleReveal,
  totp,
  onBack,
  onCopy,
  onUpdate,
  onDelete,
  onAttachNewService,
  onAttachExistingService,
  onSelectService
}: {
  container: SecretContainer;
  vault: VaultDocument;
  linkedServices: ServiceBinding[];
  revealSecret: boolean;
  onToggleReveal: () => void;
  totp?: { code: string; remainingSec: number };
  onBack: () => void;
  onCopy: (val: string, label: string, key: string, autoClear?: boolean) => Promise<void>;
  onUpdate: (patch: Partial<SecretContainer>, recordPasswordHistory?: boolean) => void;
  onDelete: () => void;
  onAttachNewService: () => void;
  onAttachExistingService: (serviceId: string) => void;
  onSelectService: (serviceId: string) => void;
}) {
  const [draftPwd, setDraftPwd] = useState(container.password);
  const [showHistory, setShowHistory] = useState(false);

  useEffect(() => {
    setDraftPwd(container.password);
  }, [container.id, container.password]);

  const unlinkedServices = vault.services.filter((s) => s.containerId !== container.id);
  const strength = evaluatePasswordStrength(container.password);

  return (
    <div className="vault-detail-pane card">
      <div className="vault-detail-head">
        <button className="btn btn-icon btn-sm vault-back-btn" onClick={onBack} title="Назад к списку">
          <ArrowLeft size={15} />
        </button>
        <div style={{ flex: 1, minWidth: 0 }}>
          <input
            className="vault-title-input"
            value={container.name}
            onChange={(e) => onUpdate({ name: e.target.value })}
            placeholder="Название связки"
          />
        </div>
        <select
          className="input"
          style={{ width: 120, height: 32, fontSize: 12.5 }}
          value={container.kind}
          onChange={(e) => onUpdate({ kind: e.target.value as SecretKind })}
        >
          <option value="password">Пароль</option>
          <option value="pin">PIN</option>
          <option value="token">Токен</option>
          <option value="key">Ключ</option>
          <option value="note">Заметка</option>
        </select>
        <button className="btn btn-icon btn-sm" onClick={onDelete} title="Удалить">
          <Trash2 size={15} />
        </button>
      </div>

      {container.kind !== "note" && (
        <div className="vault-section">
          <div className="field-group">
            <label className="field-label">Общий пароль</label>
            <div className="vault-input-row">
              <input
                className="input mono"
                type={revealSecret ? "text" : "password"}
                value={draftPwd}
                onChange={(e) => setDraftPwd(e.target.value)}
              />
              <button className="btn btn-icon" onClick={onToggleReveal}>
                {revealSecret ? <EyeOff size={15} /> : <Eye size={15} />}
              </button>
              <button
                className="btn btn-icon"
                onClick={() => setDraftPwd(generatePassword(DEFAULT_GEN_OPTS))}
                title="Сгенерировать"
              >
                <Wand2 size={15} />
              </button>
              <button
                className="btn btn-icon"
                onClick={() => void onCopy(container.password, "Пароль", "cdet_pwd", true)}
              >
                <Copy size={15} />
              </button>
            </div>
            <div style={{ display: "flex", alignItems: "center", justifyContent: "space-between", marginTop: 8, gap: 8 }}>
              <span className={`pill pill-${strength.tone}`}>{strength.label}</span>
              {draftPwd !== container.password && (
                <button
                  className="btn btn-primary btn-sm"
                  onClick={() => onUpdate({ password: draftPwd }, true)}
                >
                  Обновить для {linkedServices.length} серв.
                </button>
              )}
            </div>
          </div>

          {totp && (
            <div className="vault-totp-card">
              <div>
                <div style={{ fontSize: 11.5, color: "var(--text-secondary)" }}>Код 2FA</div>
                <div className="mono tabular" style={{ fontSize: 20, fontWeight: 700, letterSpacing: "0.08em" }}>
                  {totp.code}
                </div>
              </div>
              <button className="btn btn-sm" onClick={() => void onCopy(totp.code, "Код 2FA", "cdet_totp")}>
                {totp.remainingSec}с • Копировать
              </button>
            </div>
          )}

          <div>
            <div style={{ display: "flex", alignItems: "center", justifyContent: "space-between", marginBottom: 8 }}>
              <span className="field-label" style={{ margin: 0 }}>
                Ссылающиеся сервисы ({linkedServices.length})
              </span>
              <button className="btn btn-sm" onClick={onAttachNewService}>
                <Plus size={14} />
                <span>Добавить</span>
              </button>
            </div>

            {linkedServices.length > 0 && (
              <div style={{ display: "flex", flexWrap: "wrap", gap: 6, marginBottom: 8 }}>
                {linkedServices.map((s) => (
                  <button key={s.id} className="chip" onClick={() => onSelectService(s.id)}>
                    {s.kind === "desktop" ? <Monitor size={12} /> : <Globe size={12} />}
                    <span>{s.title}</span>
                  </button>
                ))}
              </div>
            )}

            {unlinkedServices.length > 0 && (
              <select
                className="input"
                style={{ height: 32, fontSize: 12.5 }}
                value=""
                onChange={(e) => {
                  if (e.target.value) onAttachExistingService(e.target.value);
                }}
              >
                <option value="">+ Привязать существующий сервис...</option>
                {unlinkedServices.map((s) => (
                  <option key={s.id} value={s.id}>
                    {s.title} ({s.username || "без логина"})
                  </option>
                ))}
              </select>
            )}
          </div>
        </div>
      )}

      <details className="vault-advanced-details" open={container.kind === "note"}>
        <summary className="vault-advanced-summary">
          <ChevronDown size={15} />
          <span>{container.kind === "note" ? "Текст заметки" : "Дополнительно (2FA, заметки, история смен)"}</span>
        </summary>
        <div className="vault-section" style={{ marginTop: 12 }}>
          {container.kind !== "note" && (
            <div className="field-group">
              <label className="field-label">Секрет 2FA (Base32 / otpauth://)</label>
              <input
                className="input mono"
                value={container.totpSecret}
                onChange={(e) => onUpdate({ totpSecret: e.target.value })}
              />
            </div>
          )}

          <div className="field-group">
            <label className="field-label">Заметка</label>
            <textarea
              className="input"
              rows={container.kind === "note" ? 7 : 2}
              value={container.notes}
              onChange={(e) => onUpdate({ notes: e.target.value })}
            />
          </div>

          {container.history.length > 0 && (
            <div>
              <button className="btn btn-sm" onClick={() => setShowHistory((v) => !v)}>
                <History size={14} />
                <span>История ({container.history.length})</span>
              </button>
              {showHistory && (
                <div style={{ display: "flex", flexDirection: "column", gap: 6, marginTop: 8 }}>
                  {container.history.map((h, i) => (
                    <div key={i} className="audit-group-row" style={{ padding: "8px 10px" }}>
                      <div>
                        <div className="mono" style={{ fontSize: 12.5 }}>
                          {revealSecret ? h.password : "••••••••••••"}
                        </div>
                        <div style={{ fontSize: 11.5, color: "var(--text-muted)" }}>
                          <Clock size={11} style={{ verticalAlign: "-1px", marginRight: 4 }} />
                          {formatDate(h.changedUtc)}
                        </div>
                      </div>
                      <button className="btn btn-sm" onClick={() => onUpdate({ password: h.password }, true)}>
                        Откатить
                      </button>
                    </div>
                  ))}
                </div>
              )}
            </div>
          )}
        </div>
      </details>
    </div>
  );
}

// --- Cards & Notes ---
function CardsAndNotesView({
  vault,
  editingCardId,
  setEditingCardId,
  onAddCard,
  onUpdateCard,
  onDeleteCard,
  onAddNote,
  onOpenContainer,
  onCopy
}: {
  vault: VaultDocument;
  editingCardId: string | null;
  setEditingCardId: (id: string | null) => void;
  onAddCard: () => void;
  onUpdateCard: (id: string, patch: Partial<VaultCardEntry>) => void;
  onDeleteCard: (id: string) => void;
  onAddNote: () => void;
  onOpenContainer: (id: string) => void;
  onCopy: (val: string, label: string, key: string, autoClear?: boolean) => Promise<void>;
}) {
  const noteContainers = vault.containers.filter((c) => c.kind === "note");
  const editingCard = vault.cards.find((c) => c.id === editingCardId) ?? null;

  return (
    <div style={{ display: "flex", flexDirection: "column", gap: 16 }}>
      <div className="card" style={{ padding: 20 }}>
        <div style={{ display: "flex", alignItems: "center", justifyContent: "space-between", marginBottom: 14 }}>
          <h2 style={{ margin: 0, fontSize: 16 }}>Банковские карты</h2>
          <button className="btn btn-primary btn-sm" onClick={onAddCard}>
            <Plus size={14} />
            <span>Добавить карту</span>
          </button>
        </div>

        {vault.cards.length === 0 ? (
          <div style={{ fontSize: 13, color: "var(--text-secondary)" }}>Сохранённых карт пока нет.</div>
        ) : (
          <div style={{ display: "flex", flexDirection: "column", gap: 8 }}>
            {vault.cards.map((card) => {
              const masked = card.cardNumber ? `•••• ${card.cardNumber.replace(/\s+/g, "").slice(-4)}` : "Без номера";
              return (
                <div key={card.id} className="audit-group-row">
                  <div onClick={() => setEditingCardId(card.id)} style={{ cursor: "pointer", flex: 1 }}>
                    <div style={{ fontWeight: 600 }}>{card.label || "Карта"}</div>
                    <div className="mono tabular" style={{ fontSize: 12.5, color: "var(--text-secondary)" }}>
                      {masked} • {String(card.expMonth).padStart(2, "0")}/{card.expYear}
                    </div>
                  </div>
                  <div style={{ display: "flex", gap: 6 }}>
                    <button className="btn btn-sm" onClick={() => void onCopy(card.cardNumber, "Номер", `card_${card.id}`, true)}>
                      <Copy size={14} />
                      <span>Номер</span>
                    </button>
                    <button className="btn btn-icon btn-sm" onClick={() => onDeleteCard(card.id)}>
                      <Trash2 size={14} />
                    </button>
                  </div>
                </div>
              );
            })}
          </div>
        )}

        {editingCard && (
          <div style={{ marginTop: 16, paddingTop: 16, borderTop: "1px solid var(--border-subtle)" }}>
            <div className="vault-two-col">
              <div className="field-group">
                <label className="field-label">Название</label>
                <input className="input" value={editingCard.label} onChange={(e) => onUpdateCard(editingCard.id, { label: e.target.value })} />
              </div>
              <div className="field-group">
                <label className="field-label">Держатель</label>
                <input className="input" value={editingCard.cardholderName} onChange={(e) => onUpdateCard(editingCard.id, { cardholderName: e.target.value })} />
              </div>
              <div className="field-group">
                <label className="field-label">Номер карты</label>
                <input className="input mono" value={editingCard.cardNumber} onChange={(e) => onUpdateCard(editingCard.id, { cardNumber: e.target.value })} />
              </div>
              <div style={{ display: "flex", gap: 8 }}>
                <div className="field-group" style={{ flex: 1 }}>
                  <label className="field-label">Месяц</label>
                  <input className="input tabular" type="number" min={1} max={12} value={editingCard.expMonth} onChange={(e) => onUpdateCard(editingCard.id, { expMonth: Number(e.target.value) })} />
                </div>
                <div className="field-group" style={{ flex: 1 }}>
                  <label className="field-label">Год</label>
                  <input className="input tabular" type="number" min={2024} max={2050} value={editingCard.expYear} onChange={(e) => onUpdateCard(editingCard.id, { expYear: Number(e.target.value) })} />
                </div>
              </div>
            </div>
          </div>
        )}
      </div>

      <div className="card" style={{ padding: 20 }}>
        <div style={{ display: "flex", alignItems: "center", justifyContent: "space-between", marginBottom: 14 }}>
          <h2 style={{ margin: 0, fontSize: 16 }}>Защищённые заметки</h2>
          <button className="btn btn-sm" onClick={onAddNote}>
            <Plus size={14} />
            <span>Добавить заметку</span>
          </button>
        </div>
        {noteContainers.length === 0 ? (
          <div style={{ fontSize: 13, color: "var(--text-secondary)" }}>Защищённых заметок пока нет.</div>
        ) : (
          <div style={{ display: "flex", flexDirection: "column", gap: 8 }}>
            {noteContainers.map((n) => (
              <div key={n.id} className="audit-group-row" style={{ cursor: "pointer" }} onClick={() => onOpenContainer(n.id)}>
                <div style={{ display: "flex", alignItems: "center", gap: 10 }}>
                  <FileText size={16} />
                  <div>
                    <div style={{ fontWeight: 600 }}>{n.name}</div>
                    <div style={{ fontSize: 12, color: "var(--text-secondary)" }}>
                      {n.notes.slice(0, 80) || "Пустая заметка"}
                    </div>
                  </div>
                </div>
              </div>
            ))}
          </div>
        )}
      </div>
    </div>
  );
}
