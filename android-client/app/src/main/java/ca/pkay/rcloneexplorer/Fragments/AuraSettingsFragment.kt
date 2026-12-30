package ca.pkay.rcloneexplorer.Fragments

import android.content.Intent
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.os.PowerManager
import android.provider.Settings
import android.view.LayoutInflater
import android.view.View
import android.view.ViewGroup
import android.widget.TextView
import android.widget.Toast
import androidx.fragment.app.Fragment
import androidx.preference.PreferenceManager
import ca.pkay.rcloneexplorer.Activities.MainActivity
import ca.pkay.rcloneexplorer.BuildConfig
import ca.pkay.rcloneexplorer.Database.DatabaseHandler
import ca.pkay.rcloneexplorer.R
import ca.pkay.rcloneexplorer.Rclone
import ca.pkay.rcloneexplorer.Services.RealtimeSyncService
import ca.pkay.rcloneexplorer.util.ActivityHelper
import ca.pkay.rcloneexplorer.util.AuraQuickConnectHelper
import com.google.android.material.dialog.MaterialAlertDialogBuilder
import de.felixnuesse.extract.updates.AuraUpdateService
import es.dmoral.toasty.Toasty

class AuraSettingsFragment : Fragment() {

    private lateinit var versionTitle: TextView
    private lateinit var batteryStatus: TextView
    private lateinit var themeValue: TextView

    override fun onCreateView(
        inflater: LayoutInflater,
        container: ViewGroup?,
        savedInstanceState: Bundle?
    ): View {
        return inflater.inflate(R.layout.fragment_aura_settings, container, false)
    }

    override fun onViewCreated(view: View, savedInstanceState: Bundle?) {
        super.onViewCreated(view, savedInstanceState)
        versionTitle = view.findViewById(R.id.settings_version_title)
        batteryStatus = view.findViewById(R.id.settings_battery_status)
        themeValue = view.findViewById(R.id.settings_theme_value)

        view.findViewById<View>(R.id.btn_settings_check_update).setOnClickListener {
            activity?.let { AuraUpdateService.showCheckDialog(it) }
        }
        view.findViewById<View>(R.id.row_settings_battery).setOnClickListener {
            openBatterySettings()
        }
        view.findViewById<View>(R.id.row_settings_theme).setOnClickListener {
            showThemePicker()
        }
        view.findViewById<View>(R.id.row_settings_logs).setOnClickListener {
            (activity as? MainActivity)?.openLogsScreen()
        }
        view.findViewById<View>(R.id.row_settings_qr).setOnClickListener {
            activity?.let { AuraQuickConnectHelper.startQrScanner(it) }
        }
        view.findViewById<View>(R.id.row_settings_disconnect).setOnClickListener {
            confirmDisconnect()
        }
    }

    override fun onResume() {
        super.onResume()
        activity?.title = "Настройки"
        refreshInfo()
    }

    private fun refreshInfo() {
        val ctx = context ?: return
        versionTitle.text = "AuraCloud v${BuildConfig.VERSION_NAME.substringBefore('-')}"

        val pm = ctx.getSystemService(PowerManager::class.java)
        val ignoring = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.M && pm != null) {
            pm.isIgnoringBatteryOptimizations(ctx.packageName)
        } else {
            true
        }
        batteryStatus.text = if (ignoring) {
            "Разрешено — фон не ограничивается"
        } else {
            "Ограничено — нажмите, чтобы разрешить"
        }

        val prefs = PreferenceManager.getDefaultSharedPreferences(ctx)
        val mode = prefs.getString(getString(R.string.pref_key_theme), ActivityHelper.DARK.toString())
        themeValue.text = when (mode) {
            ActivityHelper.LIGHT.toString() -> "Светлая"
            ActivityHelper.DARK.toString() -> "Тёмная"
            else -> "Системная"
        }
    }

    private fun openBatterySettings() {
        val ctx = context ?: return
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.M) {
            try {
                val intent = Intent(Settings.ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS).apply {
                    data = Uri.parse("package:${ctx.packageName}")
                }
                startActivity(intent)
                return
            } catch (_: Exception) {
            }
        }
        try {
            startActivity(Intent(Settings.ACTION_IGNORE_BATTERY_OPTIMIZATION_SETTINGS))
        } catch (_: Exception) {
            Toasty.info(ctx, "Откройте настройки батареи вручную", Toast.LENGTH_SHORT, true).show()
        }
    }

    private fun showThemePicker() {
        val ctx = context ?: return
        val labels = arrayOf("Тёмная", "Светлая", "Системная")
        val values = arrayOf(
            ActivityHelper.DARK.toString(),
            ActivityHelper.LIGHT.toString(),
            ActivityHelper.FOLLOW_SYSTEM.toString()
        )
        val prefs = PreferenceManager.getDefaultSharedPreferences(ctx)
        val current = prefs.getString(getString(R.string.pref_key_theme), ActivityHelper.DARK.toString())
        val checked = values.indexOf(current).coerceAtLeast(0)

        MaterialAlertDialogBuilder(ctx, R.style.RoundedCornersDialog)
            .setTitle("Тема оформления")
            .setSingleChoiceItems(labels, checked) { dialog, which ->
                prefs.edit().putString(getString(R.string.pref_key_theme), values[which]).apply()
                dialog.dismiss()
                activity?.recreate()
            }
            .setNegativeButton("Отмена", null)
            .show()
    }

    private fun confirmDisconnect() {
        val ctx = context ?: return
        val rclone = Rclone(ctx.applicationContext)
        val remotes = rclone.remotes.filter { !it.isRemoteType(ca.pkay.rcloneexplorer.Items.RemoteItem.LOCAL) }
        if (remotes.isEmpty()) {
            Toasty.info(ctx, "Подключённых серверов нет", Toast.LENGTH_SHORT, true).show()
            return
        }

        MaterialAlertDialogBuilder(ctx, R.style.RoundedCornersDialog)
            .setTitle("Отключить сервер?")
            .setMessage("Удалить подключение к AuraCloud с этого телефона? Локальные файлы Obsidian останутся на месте.")
            .setPositiveButton("Отключить") { _, _ ->
                val db = DatabaseHandler(ctx.applicationContext)
                for (task in db.allTasks) {
                    db.deleteTask(task.id)
                }
                for (remote in remotes) {
                    rclone.deleteRemote(remote.name)
                }
                RealtimeSyncService.syncServiceState(ctx.applicationContext)
                Toasty.success(ctx, "Сервер отключён", Toast.LENGTH_SHORT, true).show()
                (activity as? MainActivity)?.selectTab(R.id.tab_files)
            }
            .setNegativeButton("Отмена", null)
            .show()
    }
}
