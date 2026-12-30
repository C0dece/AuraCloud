package ca.pkay.rcloneexplorer.Fragments

import android.graphics.Typeface
import android.os.Bundle
import android.util.TypedValue
import android.view.Gravity
import android.view.LayoutInflater
import android.view.View
import android.view.ViewGroup
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.TextView
import androidx.fragment.app.Fragment
import ca.pkay.rcloneexplorer.Activities.MainActivity
import ca.pkay.rcloneexplorer.Database.DatabaseHandler
import ca.pkay.rcloneexplorer.Items.RemoteItem
import ca.pkay.rcloneexplorer.R
import ca.pkay.rcloneexplorer.Rclone
import ca.pkay.rcloneexplorer.Services.RealtimeSyncService
import ca.pkay.rcloneexplorer.util.AuraQuickConnectHelper
import com.google.android.material.button.MaterialButton
import com.google.android.material.card.MaterialCardView
import com.google.android.material.color.MaterialColors

class AuraHomeFragment : Fragment() {

    private lateinit var emptyState: View
    private lateinit var connectedState: View
    private lateinit var remotesContainer: LinearLayout
    private lateinit var obsidianTitle: TextView
    private lateinit var obsidianSubtitle: TextView

    private val statusListener = object : RealtimeSyncService.StatusListener {
        override fun onStatusChanged() {
            activity?.runOnUiThread {
                if (isAdded && view != null) refreshObsidianSummary()
            }
        }
    }

    override fun onCreateView(
        inflater: LayoutInflater,
        container: ViewGroup?,
        savedInstanceState: Bundle?
    ): View {
        return inflater.inflate(R.layout.fragment_aura_home, container, false)
    }

    override fun onViewCreated(view: View, savedInstanceState: Bundle?) {
        super.onViewCreated(view, savedInstanceState)
        emptyState = view.findViewById(R.id.home_empty_state)
        connectedState = view.findViewById(R.id.home_connected_state)
        remotesContainer = view.findViewById(R.id.home_remotes_container)
        obsidianTitle = view.findViewById(R.id.home_obsidian_title)
        obsidianSubtitle = view.findViewById(R.id.home_obsidian_subtitle)

        view.findViewById<View>(R.id.btn_home_qr).setOnClickListener {
            activity?.let { AuraQuickConnectHelper.startQrScanner(it) }
        }
        view.findViewById<View>(R.id.btn_home_login).setOnClickListener {
            activity?.let { AuraQuickConnectHelper.showManualLoginDialog(it) }
        }
        view.findViewById<View>(R.id.btn_home_clipboard).setOnClickListener {
            activity?.let { AuraQuickConnectHelper.connectFromClipboard(it) }
        }
        view.findViewById<View>(R.id.btn_home_obsidian).setOnClickListener {
            (activity as? MainActivity)?.selectTab(R.id.tab_sync)
        }
    }

    override fun onResume() {
        super.onResume()
        RealtimeSyncService.addListener(statusListener)
        activity?.title = "AuraCloud"
        refreshState()
    }

    override fun onPause() {
        RealtimeSyncService.removeListener(statusListener)
        super.onPause()
    }

    fun refreshState() {
        val ctx = context ?: return
        val rclone = Rclone(ctx.applicationContext)
        val remotes = rclone.remotes.filter { !it.isRemoteType(RemoteItem.LOCAL) }
        if (remotes.isEmpty()) {
            emptyState.visibility = View.VISIBLE
            connectedState.visibility = View.GONE
            return
        }

        emptyState.visibility = View.GONE
        connectedState.visibility = View.VISIBLE
        remotesContainer.removeAllViews()

        val dp = resources.displayMetrics.density
        for ((index, remote) in remotes.withIndex()) {
            val card = buildRemoteCard(remote, dp)
            if (index > 0) {
                val lp = card.layoutParams as LinearLayout.LayoutParams
                lp.topMargin = (12 * dp).toInt()
                card.layoutParams = lp
            }
            remotesContainer.addView(card)
        }

        refreshObsidianSummary()
    }

    private fun buildRemoteCard(remote: RemoteItem, dp: Float): MaterialCardView {
        val ctx = requireContext()
        val surface = MaterialColors.getColor(ctx, com.google.android.material.R.attr.colorSurface, 0)
        val outline = MaterialColors.getColor(ctx, com.google.android.material.R.attr.colorOutline, 0)
        val onSurface = MaterialColors.getColor(ctx, com.google.android.material.R.attr.colorOnSurface, 0)
        val onSurfaceVar = MaterialColors.getColor(ctx, com.google.android.material.R.attr.colorOnSurfaceVariant, 0)
        val primary = MaterialColors.getColor(ctx, com.google.android.material.R.attr.colorPrimary, 0)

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

        val header = LinearLayout(ctx).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
        }

        val icon = ImageView(ctx).apply {
            val size = (36 * dp).toInt()
            layoutParams = LinearLayout.LayoutParams(size, size)
            setImageResource(R.drawable.ic_twotone_cloud_24)
            setColorFilter(primary)
        }

        val titleCol = LinearLayout(ctx).apply {
            orientation = LinearLayout.VERTICAL
            layoutParams = LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f).apply {
                marginStart = (12 * dp).toInt()
            }
        }

        val nameText = TextView(ctx).apply {
            text = remote.name
            setTextColor(onSurface)
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 17f)
            typeface = Typeface.DEFAULT_BOLD
        }
        val subtitleText = TextView(ctx).apply {
            text = "Подключён • ${remote.typeReadable.ifBlank { remote.type }}"
            setTextColor(onSurfaceVar)
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 13f)
        }

        titleCol.addView(nameText)
        titleCol.addView(subtitleText)
        header.addView(icon)
        header.addView(titleCol)
        root.addView(header)

        val btnRow = LinearLayout(ctx).apply {
            orientation = LinearLayout.HORIZONTAL
            layoutParams = LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT,
                ViewGroup.LayoutParams.WRAP_CONTENT
            ).apply {
                topMargin = (14 * dp).toInt()
            }
        }

        val openBtn = MaterialButton(ctx).apply {
            text = "Открыть файлы"
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 14f)
            insetTop = 0
            insetBottom = 0
            cornerRadius = (10 * dp).toInt()
            layoutParams = LinearLayout.LayoutParams(0, (44 * dp).toInt(), 1f)
            setOnClickListener {
                (activity as? MainActivity)?.openRemoteExplorer(remote)
            }
        }

        val safBtn = MaterialButton(ctx, null, com.google.android.material.R.attr.materialButtonOutlinedStyle).apply {
            text = "Системные"
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 13f)
            insetTop = 0
            insetBottom = 0
            cornerRadius = (10 * dp).toInt()
            layoutParams = LinearLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, (44 * dp).toInt()).apply {
                marginStart = (8 * dp).toInt()
            }
            setOnClickListener {
                activity?.let { AuraQuickConnectHelper.openInSystemFiles(it) }
            }
        }

        btnRow.addView(openBtn)
        btnRow.addView(safBtn)
        root.addView(btnRow)
        card.addView(root)
        return card
    }

    private fun refreshObsidianSummary() {
        val ctx = context ?: return
        val db = DatabaseHandler(ctx.applicationContext)
        val mirrorTasks = db.allTasks.filter { it.realtimeEnabled }
        if (mirrorTasks.isEmpty()) {
            obsidianTitle.text = "Зеркальная папка не настроена"
            obsidianSubtitle.text = "Нажмите ниже, чтобы подключить двустороннюю синхронизацию хранилища Obsidian."
            return
        }

        val first = mirrorTasks.first()
        val st = RealtimeSyncService.getStatus(first.id)
        obsidianTitle.text = "${first.title.ifBlank { first.remotePath }} (${mirrorTasks.size})"
        obsidianSubtitle.text = when (st.state) {
            RealtimeSyncService.SyncState.SYNCING -> "Синхронизация выполняется…"
            RealtimeSyncService.SyncState.PENDING -> "Ожидает отправки изменений…"
            RealtimeSyncService.SyncState.OFFLINE -> "Нет сети — изменения сохранены"
            RealtimeSyncService.SyncState.ERROR -> "Ошибка: ${st.message.ifBlank { "проверьте журнал" }}"
            RealtimeSyncService.SyncState.IDLE -> {
                if (st.lastSyncTimestamp > 0L) {
                    val fmt = java.text.SimpleDateFormat("HH:mm", java.util.Locale.getDefault())
                    "Синхронизировано в ${fmt.format(java.util.Date(st.lastSyncTimestamp))}"
                } else {
                    "Отслеживание активно"
                }
            }
        }
    }
}
