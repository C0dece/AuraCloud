package de.felixnuesse.extract.updates.workmanager

import android.content.Context
import android.util.Log
import androidx.preference.PreferenceManager
import androidx.work.Worker
import androidx.work.WorkerParameters
import ca.pkay.rcloneexplorer.BuildConfig
import ca.pkay.rcloneexplorer.R
import de.felixnuesse.extract.extensions.tag
import de.felixnuesse.extract.notifications.AppUpdateNotification
import de.felixnuesse.extract.updates.AuraUpdateService

class UpdateWorker(private var mContext: Context, workerParams: WorkerParameters) : Worker(mContext, workerParams) {

    private val preferenceManager = PreferenceManager.getDefaultSharedPreferences(mContext)
    private val checkForUpdates = preferenceManager.getBoolean(mContext.getString(R.string.pref_key_app_updates), false)
    private val ignoredVersion = preferenceManager.getString(mContext.getString(R.string.pref_key_app_update_dismiss_current_update), "")

    override fun doWork(): Result {
        if (!checkForUpdates) {
            return Result.success()
        }

        val res = AuraUpdateService.checkForUpdate(mContext)
        if (res.error != null) {
            Log.w(tag(), "Update check failed: ${res.error}")
            return Result.success()
        }

        val found = res.latestVersion ?: BuildConfig.VERSION_NAME
        preferenceManager.edit()
            .putString(mContext.getString(R.string.pref_key_app_updates_found_update_for_version), found)
            .putString(mContext.getString(R.string.pref_key_app_updates_changelog), res.notes ?: "")
            .apply()

        if (res.updateAvailable && ignoredVersion != found) {
            AppUpdateNotification(mContext).showNotification(found)
        }

        return Result.success()
    }
}
