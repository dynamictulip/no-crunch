package com.nocrunch.rider.settings

import org.junit.jupiter.api.Assertions.assertEquals
import org.junit.jupiter.api.Assertions.assertTrue
import org.junit.jupiter.api.Test

class NoCrunchSettingsStateTest {
    @Test
    fun test_timeout_defaults_to_30_seconds() {
        assertEquals(30, NoCrunchSettingsState().testTimeoutSeconds)
    }

    @Test
    fun editor_markers_are_on_by_default() {
        assertTrue(NoCrunchSettingsState().showEditorMarkers)
    }

    @Test
    fun idle_full_run_defaults_to_300_seconds() {
        assertEquals(300, NoCrunchSettingsState().idleFullRunSeconds)
    }

    @Test
    fun enable_coverage_defaults_on() {
        assertTrue(NoCrunchSettingsState().enableCoverage)
    }
}
