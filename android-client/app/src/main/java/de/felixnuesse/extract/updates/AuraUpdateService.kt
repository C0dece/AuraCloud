package de.felixnuesse.extract.updates

import android.app.Activity
import android.content.Context
import android.content.Intent
import android.net.Uri
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.provider.Settings
import android.util.Base64
import androidx.appcompat.app.AlertDialog
import androidx.core.content.FileProvider
import ca.pkay.rcloneexplorer.BuildConfig
import ca.pkay.rcloneexplorer.R
import net.i2p.crypto.eddsa.EdDSAEngine
import net.i2p.crypto.eddsa.EdDSAPublicKey
import net.i2p.crypto.eddsa.spec.EdDSANamedCurveTable
import okhttp3.OkHttpClient
import okhttp3.Request
import org.json.JSONObject
import java.io.File
import java.security.MessageDigest
import java.security.Signature
import java.security.spec.X509EncodedKeySpec
import java.util.concurrent.TimeUnit

object AuraUpdateService {
    private const val GITHUB_REPO = "C0dece/AuraCloud"
    private const val CHANNEL = "stable"
    private const val CURRENT_API_VERSION = 1

    data class UpdateResult(
        val currentVersion: String,
        val updateAvailable: Boolean,
        val latestVersion: String? = null,
        val notes: String? = null,
        val downloadUrl: String? = null,
        val size: Long = 0,
        val sha256: String? = null,
        val signatureVerified: Boolean = false,
        val error: String? = null
    )

    private val client = OkHttpClient.Builder()
        .connectTimeout(15, TimeUnit.SECONDS)
        .readTimeout(120, TimeUnit.SECONDS)
        .followRedirects(true)
        .followSslRedirects(true)
        .build()

    fun currentCleanVersion(): String =
        BuildConfig.VERSION_NAME.substringBefore('-').trim()

    fun checkForUpdate(context: Context): UpdateResult {
        val current = currentCleanVersion()
        return try {
            val base = "https://github.com/$GITHUB_REPO/releases/latest/download"
            val manifestBytes = fetchBytes("$base/release.json")
            val sigBytes = fetchBytes("$base/release.sig")
            val pubPem = context.resources.openRawResource(R.raw.release_public)
                .bufferedReader()
                .use { it.readText() }

            if (!verifyEd25519(manifestBytes, sigBytes, pubPem)) {
                return UpdateResult(
                    current,
                    updateAvailable = false,
                    signatureVerified = false,
                    error = "Подпись Ed25519 манифеста обновлений недействительна."
                )
            }

            val root = JSONObject(String(manifestBytes, Charsets.UTF_8))
            if (root.optInt("format", 0) != 1) {
                return UpdateResult(
                    current,
                    updateAvailable = false,
                    signatureVerified = true,
                    error = "Неподдерживаемый формат release.json."
                )
            }

            val artifacts = root.optJSONArray("artifacts") ?: return UpdateResult(current, false, signatureVerified = true)
            val primaryAbi = Build.SUPPORTED_ABIS.firstOrNull() ?: "arm64-v8a"

            var bestObj: JSONObject? = null
            var bestScore = -1
            for (i in 0 until artifacts.length()) {
                val a = artifacts.getJSONObject(i)
                if (a.optString("component") != "android-client") continue
                if (a.optString("platform") != "android") continue
                if (a.optString("channel") != CHANNEL) continue
                val apiMin = a.optInt("apiMin", 1)
                val apiMax = a.optInt("apiMax", 1)
                if (CURRENT_API_VERSION < apiMin || CURRENT_API_VERSION > apiMax) continue
                val arch = a.optString("arch")
                val score = when (arch) {
                    primaryAbi -> 3
                    "universal" -> 2
                    else -> if (Build.SUPPORTED_ABIS.contains(arch)) 1 else -1
                }
                if (score > bestScore) {
                    bestScore = score
                    bestObj = a
                }
            }

            if (bestObj == null) {
                return UpdateResult(current, false, latestVersion = current, signatureVerified = true)
            }

            val latest = bestObj.optString("version").trimStart('v')
            val isNewer = compareVersions(latest, current) > 0
            UpdateResult(
                currentVersion = current,
                updateAvailable = isNewer,
                latestVersion = latest,
                notes = bestObj.optString("notes"),
                downloadUrl = bestObj.optString("url"),
                size = bestObj.optLong("size", 0L),
                sha256 = bestObj.optString("sha256"),
                signatureVerified = true
            )
        } catch (e: Exception) {
            UpdateResult(
                currentVersion = current,
                updateAvailable = false,
                error = e.message ?: "Не удалось проверить обновления."
            )
        }
    }

    @JvmStatic
    fun showCheckDialog(activity: Activity) {
        val main = Handler(Looper.getMainLooper())
        val progress = AlertDialog.Builder(activity)
            .setTitle("Обновление AuraCloud")
            .setMessage("Проверка подписи и списка версий на GitHub...")
            .setCancelable(false)
            .show()

        Thread {
            val res = checkForUpdate(activity.applicationContext)
            main.post {
                if (activity.isFinishing || activity.isDestroyed) return@post
                progress.dismiss()

                if (res.error != null) {
                    AlertDialog.Builder(activity)
                        .setTitle("Обновление AuraCloud")
                        .setMessage("Текущая версия: v${res.currentVersion}\n\n${res.error}")
                        .setPositiveButton("Закрыть", null)
                        .show()
                    return@post
                }

                if (!res.updateAvailable) {
                    AlertDialog.Builder(activity)
                        .setTitle("Обновление AuraCloud")
                        .setMessage("Установлена актуальная версия v${res.currentVersion}.\nЦифровая подпись Ed25519 подтверждена.")
                        .setPositiveButton("Ок", null)
                        .show()
                    return@post
                }

                val sizeMb = String.format("%.1f МБ", res.size / (1024.0 * 1024.0))
                val msg = buildString {
                    append("Доступна версия v${res.latestVersion} ($sizeMb)\n")
                    append("Подпись Ed25519 подтверждена.\n")
                    if (!res.notes.isNullOrBlank()) {
                        append("\n").append(res.notes)
                    }
                }
                AlertDialog.Builder(activity)
                    .setTitle("Доступно обновление")
                    .setMessage(msg)
                    .setPositiveButton("Скачать и установить") { _, _ ->
                        downloadAndInstall(activity, res)
                    }
                    .setNegativeButton("Позже", null)
                    .show()
            }
        }.start()
    }

    private fun downloadAndInstall(activity: Activity, res: UpdateResult) {
        val url = res.downloadUrl ?: return
        val expectedSha = res.sha256 ?: return
        if (!url.startsWith("https://")) return

        val main = Handler(Looper.getMainLooper())
        val dlg = AlertDialog.Builder(activity)
            .setTitle("Загрузка v${res.latestVersion}")
            .setMessage("Скачивание APK и проверка SHA-256...")
            .setCancelable(false)
            .show()

        Thread {
            try {
                val apkBytes = fetchBytes(url)
                val digest = MessageDigest.getInstance("SHA-256").digest(apkBytes)
                val actualHex = digest.joinToString("") { "%02x".format(it) }
                if (!actualHex.equals(expectedSha, ignoreCase = true)) {
                    throw IllegalStateException("Контрольная сумма SHA-256 не совпала.")
                }

                val cacheDir = activity.externalCacheDir ?: activity.cacheDir
                val outApk = File(cacheDir, "auracloud-update.apk")
                outApk.writeBytes(apkBytes)

                main.post {
                    if (activity.isFinishing || activity.isDestroyed) return@post
                    dlg.dismiss()

                    if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O &&
                        !activity.packageManager.canRequestPackageInstalls()
                    ) {
                        val permIntent = Intent(
                            Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES,
                            Uri.parse("package:${activity.packageName}")
                        )
                        activity.startActivity(permIntent)
                        return@post
                    }

                    val uri = FileProvider.getUriForFile(
                        activity,
                        "${BuildConfig.APPLICATION_ID}.fileprovider",
                        outApk
                    )
                    val install = Intent(Intent.ACTION_VIEW).apply {
                        setDataAndType(uri, "application/vnd.android.package-archive")
                        addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
                        addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
                    }
                    activity.startActivity(install)
                }
            } catch (e: Exception) {
                main.post {
                    if (activity.isFinishing || activity.isDestroyed) return@post
                    dlg.dismiss()
                    AlertDialog.Builder(activity)
                        .setTitle("Ошибка обновления")
                        .setMessage(e.message ?: "Не удалось установить обновление.")
                        .setPositiveButton("Закрыть", null)
                        .show()
                }
            }
        }.start()
    }

    private fun fetchBytes(url: String): ByteArray {
        val req = Request.Builder()
            .url(url)
            .header("User-Agent", "AuraCloud-Android/${BuildConfig.VERSION_NAME}")
            .build()
        client.newCall(req).execute().use { resp ->
            if (resp.code == 404) {
                throw IllegalStateException("Опубликованных релизов пока нет.")
            }
            if (!resp.isSuccessful) {
                throw IllegalStateException("HTTP ${resp.code} при обращении к GitHub Releases")
            }
            return resp.body?.bytes() ?: throw IllegalStateException("Пустой ответ сервера")
        }
    }

    private fun verifyEd25519(payload: ByteArray, sigFileBytes: ByteArray, pubPem: String): Boolean {
        val sigBase64 = String(sigFileBytes, Charsets.US_ASCII).trim()
        val sigBytes = Base64.decode(sigBase64, Base64.DEFAULT)

        val pemClean = pubPem
            .replace("-----BEGIN PUBLIC KEY-----", "")
            .replace("-----END PUBLIC KEY-----", "")
            .replace("\\s".toRegex(), "")
        val derBytes = Base64.decode(pemClean, Base64.DEFAULT)

        val spec = EdDSANamedCurveTable.getByName("Ed25519")
        val pubKey = EdDSAPublicKey(X509EncodedKeySpec(derBytes))
        val sgr: Signature = EdDSAEngine(MessageDigest.getInstance(spec.hashAlgorithm))
        sgr.initVerify(pubKey)
        sgr.update(payload)
        return sgr.verify(sigBytes)
    }

    private fun compareVersions(a: String, b: String): Int {
        val pa = a.substringBefore('-').split('.').map { it.toIntOrNull() ?: 0 }
        val pb = b.substringBefore('-').split('.').map { it.toIntOrNull() ?: 0 }
        val max = maxOf(pa.size, pb.size)
        for (i in 0 until max) {
            val va = pa.getOrElse(i) { 0 }
            val vb = pb.getOrElse(i) { 0 }
            if (va != vb) return va.compareTo(vb)
        }
        return 0
    }
}
