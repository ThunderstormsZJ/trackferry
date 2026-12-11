package com.trackferry.nativeapp.core

import org.json.JSONArray
import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assume.assumeTrue
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config
import java.io.File

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [35])
class NativePolicyContractTest {
    @Test
    fun sharedVectorsCrossTheActualJniBridge() {
        assumeTrue(System.getProperty("trackferry.test.nativeLibrary") != null)
        assertEquals(true, TfCoreBridge.hasCompatiblePolicyContract)
        val vectors = JSONArray(File(requireNotNull(System.getProperty("trackferry.policy.fixtures"))).readText())
        for (index in 0 until vectors.length()) {
            val vector = vectors.getJSONObject(index)
            val actual = TfCoreBridge.policyResult(vector.getJSONObject("request"))
            val expected = vector.opt("expected")
            val matches = when {
                vector.optBoolean("error") -> actual == null
                expected is JSONObject && actual is JSONObject -> {
                    val keys = expected.keys().asSequence().toSet()
                    keys == actual.keys().asSequence().toSet() && keys.all { expected.get(it) == actual.get(it) }
                }
                else -> expected == actual
            }
            assertEquals(vector.getString("name"), true, matches)
        }
    }
}
