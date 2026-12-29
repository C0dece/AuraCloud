package ca.pkay.rcloneexplorer.util

import android.app.Activity
import android.content.ClipboardManager
import android.content.Context
import android.content.Intent
import android.net.Uri
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.provider.DocumentsContract
import android.text.InputType
import android.view.ViewGroup
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.TextView
import android.widget.Toast
import androidx.appcompat.app.AlertDialog
import androidx.preference.PreferenceManager
import ca.pkay.rcloneexplorer.Activities.MainActivity
import ca.pkay.rcloneexplorer.BuildConfig
import ca.pkay.rcloneexplorer.Database.DatabaseHandler
import ca.pkay.rcloneexplorer.Items.SyncDirectionObject
import ca.pkay.rcloneexplorer.Items.Task
import ca.pkay.rcloneexplorer.Items.Trigger
import ca.pkay.rcloneexplorer.R
import ca.pkay.rcloneexplorer.Rclone
import ca.pkay.rcloneexplorer.Services.RcdService
import ca.pkay.rcloneexplorer.Services.TriggerService
import ca.pkay.rcloneexplorer.workmanager.SyncManager
import java.io.File
import com.google.android.material.dialog.MaterialAlertDialogBuilder
import com.google.zxing.integration.android.IntentIntegrator
import es.dmoral.toasty.Toasty
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import org.json.JSONObject
import java.net.InetSocketAddress
import java.net.Socket
import java.util.concurrent.TimeUnit

object AuraQuickConnectHelper {

    data class ConnectProfile(
        val name: String,
        val webUrl: String,
        val webDavUrl: String,
        val sftpHost: String,
        val sftpPort: Int,
        val username: String,
        val lanHost: String = "",
        val lanWebUrl: String = ""
    )

    private val http = OkHttpClient.Builder()
        .connectTimeout(12, TimeUnit.SECONDS)
        .readTimeout(20, TimeUnit.SECONDS)
        .followRedirects(true)
        .followSslRedirects(true)
        .build()

    @JvmStatic
    fun parseConnectInput(raw: String?): ConnectProfile? {
        if (raw.isNullOrBlank()) return null
        val text = raw.trim()

        if (text.startsWith("auracloud://", ignoreCase = true)) {
            return try {
                val uri = Uri.parse(text)
                if (!uri.host.equals("connect", ignoreCase = true)) return null
                val name = sanitizeRemoteName(uri.getQueryParameter("name") ?: "AuraCloud")
                val sftpHost = uri.getQueryParameter("sftp").orEmpty().trim()
                val sftpPort = uri.getQueryParameter("port")?.toIntOrNull()?.takeIf { it > 0 } ?: 2022
                val username = uri.getQueryParameter("user").orEmpty().trim()
                val webUrl = uri.getQueryParameter("web").orEmpty().trim()
                val webDavUrl = uri.getQueryParameter("webdav").orEmpty().trim()
                val lanHost = uri.getQueryParameter("lan").orEmpty().trim()
                val lanWebUrl = uri.getQueryParameter("lanweb").orEmpty().trim()
                val effectiveHost = sftpHost.ifBlank { lanHost }
                if (effectiveHost.isBlank() || username.isBlank()) return null
                ConnectProfile(
                    name = name,
                    webUrl = webUrl,
                    webDavUrl = webDavUrl,
                    sftpHost = effectiveHost,
                    sftpPort = sftpPort,
                    username = username,
                    lanHost = lanHost,
                    lanWebUrl = lanWebUrl
                )
            } catch (_: Exception) {
                null
            }
        }

        if (text.startsWith("{")) {
            return try {
                val obj = JSONObject(text)
                val name = sanitizeRemoteName(obj.optString("name", "AuraCloud"))
                val sftpHost = obj.optString("sftpHost").trim()
                val lanHost = obj.optString("lanHost").trim()
                val sftpPort = obj.optInt("sftpPort", 2022).takeIf { it > 0 } ?: 2022
                val username = obj.optString("username").trim()
                val webUrl = obj.optString("webUrl").trim()
                val webDavUrl = obj.optString("webDavUrl").trim()
                val lanWebUrl = obj.optString("lanWebUrl").trim()
                val effectiveHost = sftpHost.ifBlank { lanHost }
                if (effectiveHost.isBlank() || username.isBlank()) return null
                ConnectProfile(
                    name = name,
                    webUrl = webUrl,
                    webDavUrl = webDavUrl,
                    sftpHost = effectiveHost,
                    sftpPort = sftpPort,
                    username = username,
                    lanHost = lanHost,
                    lanWebUrl = lanWebUrl
                )
            } catch (_: Exception) {
                null
            }
        }

        return null
    }

    @JvmStatic
    fun startQrScanner(activity: Activity) {
        try {
            val integrator = IntentIntegrator(activity)
            integrator.setDesiredBarcodeFormats(IntentIntegrator.QR_CODE)
            integrator.setPrompt("Наведите камеру на QR-код подключения AuraCloud")
            integrator.setBeepEnabled(false)
            integrator.setOrientationLocked(false)
            integrator.initiateScan()
        } catch (e: Exception) {
            Toasty.error(activity, "Не удалось открыть камеру: ${e.message}", Toast.LENGTH_LONG, true).show()
        }
    }

    @JvmStatic
    fun handleQrResult(activity: Activity, requestCode: Int, resultCode: Int, data: Intent?): Boolean {
        val result = IntentIntegrator.parseActivityResult(requestCode, resultCode, data) ?: return false
        val contents = result.contents
        if (contents.isNullOrBlank()) {
            return true
        }
        val profile = parseConnectInput(contents)
        if (profile == null) {
            Toasty.warning(activity, "Этот QR-код не относится к AuraCloud", Toast.LENGTH_LONG, true).show()
            return true
        }
        showPasswordAndConnectDialog(activity, profile)
        return true
    }

    @JvmStatic
    fun handleDeepLink(activity: Activity, intent: Intent?): Boolean {
        val uri = intent?.data ?: return false
        if (!uri.scheme.equals("auracloud", ignoreCase = true)) return false
        val profile = parseConnectInput(uri.toString()) ?: return false
        intent.data = null
        showPasswordAndConnectDialog(activity, profile)
        return true
    }

    @JvmStatic
    fun connectFromClipboard(activity: Activity) {
        val cm = activity.getSystemService(Context.CLIPBOARD_SERVICE) as? ClipboardManager
        val text = cm?.primaryClip?.takeIf { it.itemCount > 0 }?.getItemAt(0)?.coerceToText(activity)?.toString()
        val profile = parseConnectInput(text)
        if (profile == null) {
            MaterialAlertDialogBuilder(activity, R.style.RoundedCornersDialog)
                .setTitle("Ссылка не найдена")
                .setMessage("Скопируйте ссылку auracloud://connect?... в веб-портале или на сервере (раздел «Подключить устройство») и нажмите кнопку снова.")
                .setPositiveButton("Понятно", null)
                .setNeutralButton("Войти вручную") { _, _ -> showManualLoginDialog(activity) }
                .show()
            return
        }
        showPasswordAndConnectDialog(activity, profile)
    }

    @JvmStatic
    fun showPasswordAndConnectDialog(activity: Activity, profile: ConnectProfile) {
        val pad = (20 * activity.resources.displayMetrics.density).toInt()
        val container = LinearLayout(activity).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(pad, pad / 2, pad, 0)
        }

        val info = TextView(activity).apply {
            val hostLine = if (profile.lanHost.isNotBlank() && profile.lanHost != profile.sftpHost) {
                "${profile.sftpHost}:${profile.sftpPort}\nЛокальная сеть: ${profile.lanHost}:${profile.sftpPort}"
            } else {
                "${profile.sftpHost}:${profile.sftpPort}"
            }
            text = "Сервер: $hostLine\nПользователь: ${profile.username}\n\nВведите пароль учётной записи, чтобы сразу смонтировать сетевой диск:"
            textSize = 14f
        }
        container.addView(info)

        val passInput = EditText(activity).apply {
            hint = "Пароль от AuraCloud"
            inputType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_PASSWORD
            val lp = LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT,
                ViewGroup.LayoutParams.WRAP_CONTENT
            )
            lp.topMargin = (12 * activity.resources.displayMetrics.density).toInt()
            layoutParams = lp
        }
        container.addView(passInput)

        MaterialAlertDialogBuilder(activity, R.style.RoundedCornersDialog)
            .setTitle("Подключить ${profile.name}")
            .setView(container)
            .setPositiveButton("Подключить") { _, _ ->
                val pass = passInput.text?.toString().orEmpty()
                if (pass.isBlank()) {
                    Toasty.warning(activity, "Введите пароль", Toast.LENGTH_SHORT, true).show()
                    return@setPositiveButton
                }
                createRemoteAsync(activity, profile, pass)
            }
            .setNegativeButton("Отмена", null)
            .show()
    }

    @JvmStatic
    fun showManualLoginDialog(activity: Activity) {
        val pad = (20 * activity.resources.displayMetrics.density).toInt()
        val density = activity.resources.displayMetrics.density
        val container = LinearLayout(activity).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(pad, pad / 2, pad, 0)
        }

        val serverInput = EditText(activity).apply {
            hint = "Адрес сервера (например https://cloud.example.com)"
            inputType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_URI
        }
        val userInput = EditText(activity).apply {
            hint = "Логин"
            inputType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_EMAIL_ADDRESS
            layoutParams = LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT,
                ViewGroup.LayoutParams.WRAP_CONTENT
            ).apply { topMargin = (10 * density).toInt() }
        }
        val passInput = EditText(activity).apply {
            hint = "Пароль"
            inputType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_PASSWORD
            layoutParams = LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT,
                ViewGroup.LayoutParams.WRAP_CONTENT
            ).apply { topMargin = (10 * density).toInt() }
        }

        container.addView(serverInput)
        container.addView(userInput)
        container.addView(passInput)

        MaterialAlertDialogBuilder(activity, R.style.RoundedCornersDialog)
            .setTitle("Вход в AuraCloud")
            .setMessage("Приложение само определит настройки SFTP и смонтирует диск для Файлов и Obsidian.")
            .setView(container)
            .setPositiveButton("Войти и подключить") { _, _ ->
                var url = serverInput.text?.toString().orEmpty().trim().trimEnd('/')
                val user = userInput.text?.toString().orEmpty().trim()
                val pass = passInput.text?.toString().orEmpty()
                if (url.isBlank() || user.isBlank() || pass.isBlank()) {
                    Toasty.warning(activity, "Заполните адрес, логин и пароль", Toast.LENGTH_SHORT, true).show()
                    return@setPositiveButton
                }
                if (!url.startsWith("http://", ignoreCase = true) && !url.startsWith("https://", ignoreCase = true)) {
                    url = "https://$url"
                }
                loginAndFetchProfileAsync(activity, url, user, pass)
            }
            .setNegativeButton("Отмена", null)
            .show()
    }

    private fun loginAndFetchProfileAsync(activity: Activity, baseUrl: String, user: String, pass: String) {
        val main = Handler(Looper.getMainLooper())
        val progress = AlertDialog.Builder(activity)
            .setTitle("Подключение к AuraCloud")
            .setMessage("Авторизация и получение настроек диска…")
            .setCancelable(false)
            .show()

        Thread {
            try {
                val jsonBody = JSONObject().apply {
                    put("username", user)
                    put("password", pass)
                }.toString()
                val loginReq = Request.Builder()
                    .url("$baseUrl/api/auth/login")
                    .post(jsonBody.toRequestBody("application/json; charset=utf-8".toMediaType()))
                    .build()

                val token = http.newCall(loginReq).execute().use { resp ->
                    val bodyStr = resp.body?.string().orEmpty()
                    if (!resp.isSuccessful) {
                        val errMsg = runCatching { JSONObject(bodyStr).optString("error") }.getOrNull()
                        throw IllegalStateException(if (!errMsg.isNullOrBlank()) errMsg else "Ошибка входа (HTTP ${resp.code})")
                    }
                    val obj = JSONObject(bodyStr)
                    obj.optString("token").ifBlank { throw IllegalStateException("Сервер не вернул токен авторизации") }
                }

                val profileReq = Request.Builder()
                    .url("$baseUrl/api/device/profile")
                    .header("Authorization", "Bearer $token")
                    .get()
                    .build()

                val profile = http.newCall(profileReq).execute().use { resp ->
                    val bodyStr = resp.body?.string().orEmpty()
                    if (!resp.isSuccessful) {
                        throw IllegalStateException("Не удалось получить профиль устройства (HTTP ${resp.code})")
                    }
                    val obj = JSONObject(bodyStr)
                    val sftpHost = obj.optString("sftpHost").ifBlank { Uri.parse(baseUrl).host.orEmpty() }
                    val lanHost = obj.optString("lanHost")
                    val sftpPort = obj.optInt("sftpPort", 2022).takeIf { it > 0 } ?: 2022
                    val actualUser = obj.optString("username", user)
                    ConnectProfile(
                        name = "AuraCloud",
                        webUrl = obj.optString("webUrl", baseUrl),
                        webDavUrl = obj.optString("webDavUrl", baseUrl),
                        sftpHost = sftpHost,
                        sftpPort = sftpPort,
                        username = actualUser,
                        lanHost = lanHost,
                        lanWebUrl = obj.optString("lanWebUrl")
                    )
                }

                main.post {
                    if (activity.isFinishing || activity.isDestroyed) return@post
                    progress.dismiss()
                    createRemoteAsync(activity, profile, pass)
                }
            } catch (e: Exception) {
                main.post {
                    if (activity.isFinishing || activity.isDestroyed) return@post
                    progress.dismiss()
                    MaterialAlertDialogBuilder(activity, R.style.RoundedCornersDialog)
                        .setTitle("Не удалось подключиться")
                        .setMessage(e.message ?: "Проверьте адрес сервера и учётные данные.")
                        .setPositiveButton("Закрыть", null)
                        .show()
                }
            }
        }.start()
    }

    private fun createRemoteAsync(activity: Activity, profile: ConnectProfile, password: String) {
        val main = Handler(Looper.getMainLooper())
        val progress = AlertDialog.Builder(activity)
            .setTitle("Настройка диска")
            .setMessage("Выбор лучшего маршрута и монтирование ${profile.name}…")
            .setCancelable(false)
            .show()

        Thread {
            try {
                // Prefer LAN if directly reachable on this Wi-Fi network
                val useLan = profile.lanHost.isNotBlank() && isTcpReachable(profile.lanHost, profile.sftpPort, 700)
                val targetHost = if (useLan) profile.lanHost else profile.sftpHost

                val rclone = Rclone(activity.applicationContext)
                // Remove existing remote with same name cleanly before recreating
                if (rclone.remotes.any { it.name.equals(profile.name, ignoreCase = true) }) {
                    rclone.deleteRemote(profile.name)
                }

                val opts = mutableListOf(
                    profile.name,
                    "sftp",
                    "host", targetHost,
                    "port", profile.sftpPort.toString(),
                    "user", profile.username,
                    "pass", password,
                    "shell_type", "unix"
                )
                val proc = rclone.configCreate(opts)
                    ?: throw IllegalStateException("Не удалось запустить движок rclone")
                val code = proc.waitFor()
                if (code != 0) {
                    val err = proc.errorStream.bufferedReader().use { it.readText() }.trim()
                    throw IllegalStateException(err.ifBlank { "Ошибка создания подключения (код $code)" })
                }

                // Enable SAF VirtualContentProvider so Obsidian & Files app see the disk immediately
                val prefs = PreferenceManager.getDefaultSharedPreferences(activity.applicationContext)
                prefs.edit()
                    .putBoolean(activity.getString(R.string.pref_key_enable_vcp), true)
                    .putBoolean(activity.getString(R.string.pref_key_vcp_declare_local), true)
                    .apply()

                // Start background RcdService so VirtualContentProvider is warm
                try {
                    val svc = Intent(activity.applicationContext, RcdService::class.java)
                    if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
                        activity.applicationContext.startForegroundService(svc)
                    } else {
                        activity.applicationContext.startService(svc)
                    }
                } catch (_: Exception) {
                }

                main.post {
                    if (activity.isFinishing || activity.isDestroyed) return@post
                    progress.dismiss()
                    if (activity is MainActivity) {
                        activity.startRemotesFragment()
                    }
                    val routeLabel = if (useLan) "локальная сеть (высокая скорость)" else "интернет (WAN)"
                    MaterialAlertDialogBuilder(activity, R.style.RoundedCornersDialog)
                        .setTitle("Диск AuraCloud подключён")
                        .setMessage("Маршрут: $routeLabel ($targetHost:${profile.sftpPort})\n\nСетевой диск уже доступен в системном приложении «Файлы» и готов для подключения в Obsidian.")
                        .setPositiveButton("Настроить Obsidian") { _, _ -> showObsidianSyncDialog(activity) }
                        .setNeutralButton("Открыть Файлы") { _, _ -> openInSystemFiles(activity) }
                        .setNegativeButton("Готово", null)
                        .show()
                }
            } catch (e: Exception) {
                main.post {
                    if (activity.isFinishing || activity.isDestroyed) return@post
                    progress.dismiss()
                    MaterialAlertDialogBuilder(activity, R.style.RoundedCornersDialog)
                        .setTitle("Ошибка настройки диска")
                        .setMessage(e.message ?: "Не удалось создать подключение.")
                        .setPositiveButton("Закрыть", null)
                        .show()
                }
            }
        }.start()
    }

    @JvmStatic
    fun showObsidianGuideDialog(activity: Activity) {
        showObsidianSyncDialog(activity)
    }

    @JvmStatic
    fun showObsidianSyncDialog(activity: Activity) {
        val rclone = Rclone(activity.applicationContext)
        val remotes = rclone.remotes
        if (remotes.isEmpty()) {
            Toasty.warning(activity, "Сначала подключите сервер AuraCloud", Toast.LENGTH_SHORT, true).show()
            return
        }
        val targetRemote = remotes.firstOrNull { it.name.equals("AuraCloud", ignoreCase = true) } ?: remotes.first()

        val density = activity.resources.displayMetrics.density
        val pad = (20 * density).toInt()
        val container = LinearLayout(activity).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(pad, pad / 2, pad, 0)
        }

        val hintText = TextView(activity).apply {
            text = "Obsidian на Android работает с локальной папкой. AuraCloud будет двусторонне синхронизировать её с сервером ${targetRemote.name}:"
            textSize = 13.5f
        }
        val remoteLabel = TextView(activity).apply {
            text = "Папка на сервере"
            textSize = 12f
            layoutParams = LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT,
                ViewGroup.LayoutParams.WRAP_CONTENT
            ).apply { topMargin = (12 * density).toInt() }
        }
        val remotePathInput = EditText(activity).apply {
            setText("Obsidian")
            hint = "Например: Obsidian"
            inputType = InputType.TYPE_CLASS_TEXT
        }
        val localLabel = TextView(activity).apply {
            text = "Папка на телефоне (её открыть в Obsidian)"
            textSize = 12f
            layoutParams = LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT,
                ViewGroup.LayoutParams.WRAP_CONTENT
            ).apply { topMargin = (10 * density).toInt() }
        }
        val defaultLocal = File(
            android.os.Environment.getExternalStoragePublicDirectory(android.os.Environment.DIRECTORY_DOCUMENTS),
            "Obsidian"
        ).absolutePath
        val localPathInput = EditText(activity).apply {
            setText(defaultLocal)
            inputType = InputType.TYPE_CLASS_TEXT
        }
        val intervalLabel = TextView(activity).apply {
            text = "Автосинхронизация, минут"
            textSize = 12f
            layoutParams = LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT,
                ViewGroup.LayoutParams.WRAP_CONTENT
            ).apply { topMargin = (10 * density).toInt() }
        }
        val intervalInput = EditText(activity).apply {
            setText("15")
            inputType = InputType.TYPE_CLASS_NUMBER
        }

        container.addView(hintText)
        container.addView(remoteLabel)
        container.addView(remotePathInput)
        container.addView(localLabel)
        container.addView(localPathInput)
        container.addView(intervalLabel)
        container.addView(intervalInput)

        MaterialAlertDialogBuilder(activity, R.style.RoundedCornersDialog)
            .setTitle("Синхронизация для Obsidian")
            .setView(container)
            .setPositiveButton("Сохранить и синхронизировать") { _, _ ->
                val remotePath = remotePathInput.text?.toString().orEmpty().trim().trim('/')
                val localPath = localPathInput.text?.toString().orEmpty().trim()
                val intervalMin = intervalInput.text?.toString()?.toIntOrNull()?.coerceAtLeast(5) ?: 15
                if (remotePath.isBlank() || localPath.isBlank()) {
                    Toasty.warning(activity, "Укажите обе папки", Toast.LENGTH_SHORT, true).show()
                    return@setPositiveButton
                }

                try {
                    val localDir = File(localPath)
                    if (!localDir.exists()) {
                        localDir.mkdirs()
                    }

                    val db = DatabaseHandler(activity.applicationContext)
                    val taskTitle = "Obsidian (${targetRemote.name})"
                    val existingTask = db.allTasks.firstOrNull {
                        it.title == taskTitle || (it.localPath == localPath && it.remoteId == targetRemote.name)
                    }
                    val savedTask: Task
                    if (existingTask != null) {
                        existingTask.title = taskTitle
                        existingTask.remoteId = targetRemote.name
                        existingTask.remoteType = targetRemote.type
                        existingTask.remotePath = remotePath
                        existingTask.localPath = localPath
                        existingTask.direction = SyncDirectionObject.SYNC_BIDIRECTIONAL_INITIAL
                        existingTask.wifionly = false
                        db.updateTask(existingTask)
                        savedTask = existingTask
                    } else {
                        val t = Task(-1L).apply {
                            title = taskTitle
                            remoteId = targetRemote.name
                            remoteType = targetRemote.type
                            this.remotePath = remotePath
                            this.localPath = localPath
                            direction = SyncDirectionObject.SYNC_BIDIRECTIONAL_INITIAL
                            wifionly = false
                        }
                        savedTask = db.createTask(t)
                    }

                    val triggerTitle = "Автосинхронизация $taskTitle"
                    val existingTrigger = db.allTrigger.firstOrNull { it.triggerTarget == savedTask.id }
                    val savedTrigger: Trigger
                    if (existingTrigger != null) {
                        existingTrigger.title = triggerTitle
                        existingTrigger.type = Trigger.TRIGGER_TYPE_INTERVAL
                        existingTrigger.time = intervalMin
                        existingTrigger.isEnabled = true
                        db.updateTrigger(existingTrigger)
                        savedTrigger = existingTrigger
                    } else {
                        val tr = Trigger(Trigger.TRIGGER_ID_DOESNTEXIST).apply {
                            title = triggerTitle
                            type = Trigger.TRIGGER_TYPE_INTERVAL
                            time = intervalMin
                            triggerTarget = savedTask.id
                            isEnabled = true
                        }
                        savedTrigger = db.createTrigger(tr)
                    }

                    TriggerService(activity.applicationContext).queueSingleTrigger(savedTrigger)
                    SyncManager(activity.applicationContext).queue(savedTask)

                    MaterialAlertDialogBuilder(activity, R.style.RoundedCornersDialog)
                        .setTitle("Синхронизация запущена")
                        .setMessage(
                            "Папка на телефоне:\n$localPath\n\n" +
                            "Откройте её в Obsidian как хранилище.\n" +
                            "Обмен с сервером идёт каждые $intervalMin мин. " +
                            "На Huawei разрешите приложению работу в фоне в настройках батареи."
                        )
                        .setPositiveButton("Понятно", null)
                        .show()
                } catch (e: Exception) {
                    Toasty.error(activity, "Ошибка настройки: ${e.message}", Toast.LENGTH_LONG, true).show()
                }
            }
            .setNegativeButton("Отмена", null)
            .show()
    }

    @JvmStatic
    fun openInSystemFiles(activity: Activity) {
        try {
            val rootUri = DocumentsContract.buildRootUri(BuildConfig.VCP_AUTHORITY, "rclone")
            val viewIntent = Intent(Intent.ACTION_VIEW).apply {
                setDataAndType(rootUri, DocumentsContract.Root.MIME_TYPE_ITEM)
                addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
            }
            activity.startActivity(viewIntent)
        } catch (_: Exception) {
            try {
                val treeIntent = Intent(Intent.ACTION_OPEN_DOCUMENT_TREE)
                activity.startActivity(treeIntent)
            } catch (e: Exception) {
                Toasty.info(activity, "Откройте приложение «Файлы» и выберите слева AuraCloud", Toast.LENGTH_LONG, true).show()
            }
        }
    }

    private fun isTcpReachable(host: String, port: Int, timeoutMs: Int): Boolean {
        return try {
            Socket().use { socket ->
                socket.connect(InetSocketAddress(host, port), timeoutMs)
                true
            }
        } catch (_: Exception) {
            false
        }
    }

    private fun sanitizeRemoteName(raw: String): String {
        val cleaned = raw.trim().replace(Regex("[^A-Za-z0-9._-]"), "_")
        return cleaned.ifBlank { "AuraCloud" }
    }
}
