package ca.pkay.rcloneexplorer.Fragments

import android.graphics.Typeface
import android.os.Bundle
import android.text.InputType
import android.util.TypedValue
import android.view.Gravity
import android.view.LayoutInflater
import android.view.View
import android.view.ViewGroup
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.TextView
import android.widget.Toast
import androidx.fragment.app.Fragment
import ca.pkay.rcloneexplorer.Database.DatabaseHandler
import ca.pkay.rcloneexplorer.Items.SyncDirectionObject
import ca.pkay.rcloneexplorer.Items.Task
import ca.pkay.rcloneexplorer.R
import ca.pkay.rcloneexplorer.Rclone
import ca.pkay.rcloneexplorer.Services.RealtimeSyncService
import ca.pkay.rcloneexplorer.Services.TriggerService
import com.google.android.material.button.MaterialButton
import com.google.android.material.card.MaterialCardView
import com.google.android.material.color.MaterialColors
import com.google.android.material.dialog.MaterialAlertDialogBuilder
import com.google.android.material.materialswitch.MaterialSwitch
import es.dmoral.toasty.Toasty
import java.io.File
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale

class AuraSyncFragment : Fragment() {

    private lateinit var emptyState: View
    private lateinit var listContainer: LinearLayout

    private val statusListener = object : RealtimeSyncService.StatusListener {
        override fun onStatusChanged() {
            activity?.runOnUiThread {
                if (isAdded && view != null) refreshList()
            }
        }
    }

    override fun onCreateView(
        inflater: LayoutInflater,
        container: ViewGroup?,
        savedInstanceState: Bundle?
    ): View {
        return inflater.inflate(R.layout.fragment_aura_sync, container, false)
    }

    override fun onViewCreated(view: View, savedInstanceState: Bundle?) {
        super.onViewCreated(view, savedInstanceState)
        emptyState = view.findViewById(R.id.sync_empty_state)
        listContainer = view.findViewById(R.id.sync_list_container)

        view.findViewById<View>(R.id.btn_sync_add).setOnClickListener {
            showAddOrEditDialog(null)
        }
        view.findViewById<View>(R.id.btn_sync_setup_obsidian).setOnClickListener {
            showAddOrEditDialog(null)
        }
    }

    override fun onResume() {
        super.onResume()
        activity?.title = "Синхронизация"
        RealtimeSyncService.addListener(statusListener)
        refreshList()
    }

    override fun onPause() {
        RealtimeSyncService.removeListener(statusListener)
        super.onPause()
    }

    private fun refreshList() {
        val ctx = context ?: return
        val db = DatabaseHandler(ctx.applicationContext)
        val tasks = db.allTasks.sortedBy { it.title }
        if (tasks.isEmpty()) {
            emptyState.visibility = View.VISIBLE
            listContainer.removeAllViews()
            return
        }

        emptyState.visibility = View.GONE
        listContainer.removeAllViews()

        val dp = resources.displayMetrics.density
        for ((index, task) in tasks.withIndex()) {
            val card = buildTaskCard(task, dp)
            if (index > 0) {
                val lp = card.layoutParams as LinearLayout.LayoutParams
                lp.topMargin = (12 * dp).toInt()
                card.layoutParams = lp
            }
            listContainer.addView(card)
        }
    }

    private fun buildTaskCard(task: Task, dp: Float): MaterialCardView {
        val ctx = requireContext()
        val surface = MaterialColors.getColor(ctx, com.google.android.material.R.attr.colorSurface, 0)
        val outline = MaterialColors.getColor(ctx, com.google.android.material.R.attr.colorOutline, 0)
        val onSurface = MaterialColors.getColor(ctx, com.google.android.material.R.attr.colorOnSurface, 0)
        val onSurfaceVar = MaterialColors.getColor(ctx, com.google.android.material.R.attr.colorOnSurfaceVariant, 0)
        val primary = MaterialColors.getColor(ctx, com.google.android.material.R.attr.colorPrimary, 0)
        val errorColor = MaterialColors.getColor(ctx, com.google.android.material.R.attr.colorError, 0)

        val st = RealtimeSyncService.getStatus(task.id)
        val card = MaterialCardView(ctx).apply {
            layoutParams = LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT,
                ViewGroup.LayoutParams.WRAP_CONTENT
            )
            radius = 12 * dp
            cardElevation = 0f
            setCardBackgroundColor(surface)
            strokeColor = outline
            strokeWidth = (1 * dp).toInt()
        }

        val root = LinearLayout(ctx).apply {
            orientation = LinearLayout.VERTICAL
            val pad = (16 * dp).toInt()
            setPadding(pad, pad, pad, pad)
        }

        val topRow = LinearLayout(ctx).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
        }

        val titleText = TextView(ctx).apply {
            text = task.title.ifBlank { task.remotePath }
            setTextColor(onSurface)
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 16f)
            typeface = Typeface.DEFAULT_BOLD
            layoutParams = LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f)
        }

        val autoSwitch = MaterialSwitch(ctx).apply {
            isChecked = task.realtimeEnabled
            contentDescription = "Автосинхронизация"
            setOnCheckedChangeListener { _, checked ->
                val db = DatabaseHandler(ctx.applicationContext)
                task.realtimeEnabled = checked
                if (checked) {
                    task.direction = SyncDirectionObject.SYNC_BIDIRECTIONAL
                    removeLegacyTriggers(ctx.applicationContext, db, task.id)
                }
                db.updateTask(task)
                RealtimeSyncService.syncServiceState(ctx.applicationContext)
                if (checked) {
                    RealtimeSyncService.syncTaskNow(ctx.applicationContext, task.id)
                }
            }
        }

        topRow.addView(titleText)
        topRow.addView(autoSwitch)
        root.addView(topRow)

        val pathText = TextView(ctx).apply {
            val cleanRemote = task.remotePath.trimStart('/')
            text = "${task.localPath}\n↔ ${task.remoteId}:$cleanRemote"
            setTextColor(onSurfaceVar)
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 12.5f)
            layoutParams = LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT,
                ViewGroup.LayoutParams.WRAP_CONTENT
            ).apply { topMargin = (6 * dp).toInt() }
        }
        root.addView(pathText)

        val statusText = TextView(ctx).apply {
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 12.5f)
            layoutParams = LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT,
                ViewGroup.LayoutParams.WRAP_CONTENT
            ).apply { topMargin = (8 * dp).toInt() }

            when {
                !task.realtimeEnabled -> {
                    text = "Пауза (автосинхронизация выключена)"
                    setTextColor(onSurfaceVar)
                }
                st.state == RealtimeSyncService.SyncState.SYNCING -> {
                    text = "Синхронизация выполняется…"
                    setTextColor(primary)
                }
                st.state == RealtimeSyncService.SyncState.PENDING -> {
                    text = "Обнаружены изменения, отправка…"
                    setTextColor(primary)
                }
                st.state == RealtimeSyncService.SyncState.OFFLINE -> {
                    text = "Офлайн — ждёт подключения к сети"
                    setTextColor(onSurfaceVar)
                }
                st.state == RealtimeSyncService.SyncState.ERROR -> {
                    val cleanErr = RealtimeSyncService.formatErrorMessage(st.message)
                    text = "Ошибка: ${cleanErr.ifBlank { "нажмите для подробностей" }}"
                    setTextColor(errorColor)
                    setOnClickListener {
                        MaterialAlertDialogBuilder(ctx, R.style.RoundedCornersDialog)
                            .setTitle("Ошибка синхронизации")
                            .setMessage(cleanErr.ifBlank { "Не удалось выполнить rclone bisync. Откройте «Журнал синхронизации» в настройках." })
                            .setPositiveButton("Пересоздать зеркало") { _, _ ->
                                RealtimeSyncService.resyncTaskNow(ctx.applicationContext, task.id)
                                Toasty.info(ctx, "Запущено восстановление зеркала (--resync)", Toast.LENGTH_SHORT, true).show()
                            }
                            .setNegativeButton("Закрыть", null)
                            .show()
                    }
                }
                st.lastSyncTimestamp > 0L -> {
                    val fmt = SimpleDateFormat("dd.MM HH:mm", Locale.getDefault())
                    text = "Синхронизировано · ${fmt.format(Date(st.lastSyncTimestamp))}"
                    setTextColor(primary)
                }
                else -> {
                    text = "Готово — отслеживание изменений активно"
                    setTextColor(onSurfaceVar)
                }
            }
        }
        root.addView(statusText)

        val btnRow = LinearLayout(ctx).apply {
            orientation = LinearLayout.HORIZONTAL
            layoutParams = LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT,
                ViewGroup.LayoutParams.WRAP_CONTENT
            ).apply { topMargin = (12 * dp).toInt() }
        }

        val primaryContainer = MaterialColors.getColor(ctx, com.google.android.material.R.attr.colorPrimaryContainer, 0)
        val onPrimaryContainer = MaterialColors.getColor(ctx, com.google.android.material.R.attr.colorOnPrimaryContainer, 0)
        val syncNowBtn = MaterialButton(ctx).apply {
            text = "Обновить"
            backgroundTintList = android.content.res.ColorStateList.valueOf(primaryContainer)
            setTextColor(onPrimaryContainer)
            elevation = 0f
            stateListAnimator = null
            maxLines = 1
            ellipsize = android.text.TextUtils.TruncateAt.END
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 13f)
            insetTop = 0
            insetBottom = 0
            cornerRadius = (10 * dp).toInt()
            layoutParams = LinearLayout.LayoutParams(0, (40 * dp).toInt(), 1f)
            setOnClickListener {
                if (!task.realtimeEnabled) {
                    val db = DatabaseHandler(ctx.applicationContext)
                    task.realtimeEnabled = true
                    db.updateTask(task)
                    RealtimeSyncService.syncServiceState(ctx.applicationContext)
                }
                RealtimeSyncService.syncTaskNow(ctx.applicationContext, task.id)
                Toasty.info(ctx, "Запущена проверка и синхронизация", Toast.LENGTH_SHORT, true).show()
            }
        }

        val editBtn = MaterialButton(ctx, null, com.google.android.material.R.attr.materialButtonOutlinedStyle).apply {
            text = "Изм."
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 13f)
            insetTop = 0
            insetBottom = 0
            cornerRadius = (10 * dp).toInt()
            layoutParams = LinearLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, (40 * dp).toInt()).apply {
                marginStart = (8 * dp).toInt()
            }
            setOnClickListener { showAddOrEditDialog(task) }
        }

        val deleteBtn = MaterialButton(ctx, null, com.google.android.material.R.attr.materialButtonOutlinedStyle).apply {
            text = "Удал."
            setTextColor(errorColor)
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 13f)
            insetTop = 0
            insetBottom = 0
            cornerRadius = (10 * dp).toInt()
            layoutParams = LinearLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, (40 * dp).toInt()).apply {
                marginStart = (8 * dp).toInt()
            }
            setOnClickListener { confirmDelete(task) }
        }

        btnRow.addView(syncNowBtn)
        btnRow.addView(editBtn)
        btnRow.addView(deleteBtn)
        root.addView(btnRow)
        card.addView(root)
        return card
    }

    private fun confirmDelete(task: Task) {
        val ctx = requireContext()
        MaterialAlertDialogBuilder(ctx, R.style.RoundedCornersDialog)
            .setTitle("Удалить синхронизацию?")
            .setMessage("Локальные файлы на телефоне и файлы на сервере НЕ будут удалены.")
            .setPositiveButton("Удалить") { _, _ ->
                val db = DatabaseHandler(ctx.applicationContext)
                removeLegacyTriggers(ctx.applicationContext, db, task.id)
                db.deleteTask(task.id)
                RealtimeSyncService.syncServiceState(ctx.applicationContext)
                refreshList()
            }
            .setNegativeButton("Отмена", null)
            .show()
    }

    private fun showAddOrEditDialog(existing: Task?) {
        val ctx = requireContext()
        val rclone = Rclone(ctx.applicationContext)
        val remotes = rclone.remotes.filter { !it.isRemoteType(ca.pkay.rcloneexplorer.Items.RemoteItem.LOCAL) }
        if (remotes.isEmpty()) {
            Toasty.warning(ctx, "Сначала подключите сервер AuraCloud на вкладке «Файлы»", Toast.LENGTH_SHORT, true).show()
            return
        }
        val targetRemote = remotes.firstOrNull { it.name.equals("AuraCloud", ignoreCase = true) } ?: remotes.first()

        val dp = resources.displayMetrics.density
        val pad = (20 * dp).toInt()
        val container = LinearLayout(ctx).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(pad, pad / 2, pad, 0)
        }

        val remoteLabel = TextView(ctx).apply {
            text = "Папка на сервере (${targetRemote.name})"
            textSize = 12f
        }
        val remoteInput = EditText(ctx).apply {
            setText(existing?.remotePath ?: "Obsidian")
            hint = "Например: Obsidian"
            inputType = InputType.TYPE_CLASS_TEXT
        }

        val localLabel = TextView(ctx).apply {
            text = "Папка на телефоне"
            textSize = 12f
            layoutParams = LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT,
                ViewGroup.LayoutParams.WRAP_CONTENT
            ).apply { topMargin = (12 * dp).toInt() }
        }
        val defaultLocal = File(
            android.os.Environment.getExternalStoragePublicDirectory(android.os.Environment.DIRECTORY_DOCUMENTS),
            "Obsidian"
        ).absolutePath
        val localInput = EditText(ctx).apply {
            setText(existing?.localPath ?: defaultLocal)
            inputType = InputType.TYPE_CLASS_TEXT
        }

        val titleLabel = TextView(ctx).apply {
            text = "Название (необязательно)"
            textSize = 12f
            layoutParams = LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT,
                ViewGroup.LayoutParams.WRAP_CONTENT
            ).apply { topMargin = (12 * dp).toInt() }
        }
        val titleInput = EditText(ctx).apply {
            setText(existing?.title ?: "Obsidian (${targetRemote.name})")
            inputType = InputType.TYPE_CLASS_TEXT
        }

        container.addView(remoteLabel)
        container.addView(remoteInput)
        container.addView(localLabel)
        container.addView(localInput)
        container.addView(titleLabel)
        container.addView(titleInput)

        MaterialAlertDialogBuilder(ctx, R.style.RoundedCornersDialog)
            .setTitle(if (existing == null) "Зеркальная папка" else "Изменить папку")
            .setView(container)
            .setPositiveButton("Сохранить") { _, _ ->
                val remotePath = remoteInput.text?.toString().orEmpty().trim().trim('/')
                val localPath = localInput.text?.toString().orEmpty().trim()
                val titleVal = titleInput.text?.toString().orEmpty().trim().ifBlank { remotePath }
                if (remotePath.isBlank() || localPath.isBlank()) {
                    Toasty.warning(ctx, "Укажите обе папки", Toast.LENGTH_SHORT, true).show()
                    return@setPositiveButton
                }
                val localDir = File(localPath)
                if (!localDir.exists()) {
                    localDir.mkdirs()
                }
                val db = DatabaseHandler(ctx.applicationContext)
                val saved: Task
                if (existing != null) {
                    existing.title = titleVal
                    existing.remoteId = targetRemote.name
                    existing.remoteType = targetRemote.type
                    existing.remotePath = remotePath
                    existing.localPath = localPath
                    existing.direction = SyncDirectionObject.SYNC_BIDIRECTIONAL_INITIAL
                    existing.wifionly = false
                    existing.realtimeEnabled = true
                    db.updateTask(existing)
                    saved = existing
                } else {
                    val t = Task(-1L).apply {
                        title = titleVal
                        remoteId = targetRemote.name
                        remoteType = targetRemote.type
                        this.remotePath = remotePath
                        this.localPath = localPath
                        direction = SyncDirectionObject.SYNC_BIDIRECTIONAL_INITIAL
                        wifionly = false
                        realtimeEnabled = true
                    }
                    saved = db.createTask(t)
                }

                removeLegacyTriggers(ctx.applicationContext, db, saved.id)
                RealtimeSyncService.syncServiceState(ctx.applicationContext)
                RealtimeSyncService.syncTaskNow(ctx.applicationContext, saved.id)
                refreshList()
            }
            .setNegativeButton("Отмена", null)
            .show()
    }

    private fun removeLegacyTriggers(appCtx: android.content.Context, db: DatabaseHandler, taskId: Long) {
        val triggerService = TriggerService(appCtx)
        for (old in db.allTrigger.filter { it.triggerTarget == taskId }) {
            try {
                triggerService.cancelTrigger(old.id)
            } catch (_: Exception) {
            }
            db.deleteTrigger(old.id)
        }
    }
}
