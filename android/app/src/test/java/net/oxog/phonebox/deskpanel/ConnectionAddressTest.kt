package net.oxog.phonebox.deskpanel

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/** Addresses typed in the connection settings, and where the phone looks for the computer on another network. */
class ConnectionAddressTest {
    @Test
    fun typedAddressesAreSplitAndDeduplicated() {
        assertEquals(listOf("192.168.1.20", "desk.lan", "10.0.0.5"),
            AgentLink.parseManualHosts(" 192.168.1.20, desk.lan;10.0.0.5  192.168.1.20 "))
    }

    @Test
    fun emptyTextClearsTheList() {
        assertEquals(emptyList<String>(), AgentLink.parseManualHosts(""))
        assertEquals(emptyList<String>(), AgentLink.parseManualHosts(" , ; "))
    }

    @Test
    fun anythingThatIsNotAnAddressIsRefused() {
        assertNull(AgentLink.parseManualHosts("bad_host"))
        assertNull(AgentLink.parseManualHosts("https://192.168.1.20"))
        assertNull(AgentLink.parseManualHosts("192.168.1.20:8766"))
        assertNull(AgentLink.parseManualHosts("-desk.lan"))
        assertNull(AgentLink.parseManualHosts((1..9).joinToString(",") { "10.0.0.$it" }))
    }

    @Test
    fun hostNamesFollowDnsRules() {
        assertTrue(AgentLink.PairLink.isHostName("upi20.local"))
        assertTrue(AgentLink.PairLink.isHostName("192.168.0.222"))
        assertFalse(AgentLink.PairLink.isHostName("a".repeat(64) + ".lan"))
        assertFalse(AgentLink.PairLink.isHostName("desk..lan"))
    }

    @Test
    fun theSearchCoversThePhonesSubnetButNotThePhone() {
        val c = AgentLink.searchCandidates("192.168.0.111", 24, emptyList())
        assertEquals(253, c.size)
        assertFalse("192.168.0.111" in c)
        assertTrue(c.all { it.startsWith("192.168.0.") })
        assertFalse("192.168.0.0" in c || "192.168.0.255" in c)
    }

    @Test
    fun thePairedLastNumberIsTriedFirst() {
        // paired at 10.46.100.147 on another network: on this one, .147 is the best guess
        val c = AgentLink.searchCandidates("192.168.0.111", 24, listOf("10.46.100.147"))
        assertEquals("192.168.0.147", c.first())
    }

    @Test
    fun withoutAnIpv4AddressThereIsNothingToSearch() {
        assertEquals(emptyList<String>(), AgentLink.searchCandidates("", 24, listOf("192.168.0.222")))
        assertEquals(emptyList<String>(), AgentLink.searchCandidates("fe80::1", 64, emptyList()))
    }

    @Test
    fun onlyPrivateRangesAreSearched() {
        for (own in listOf("10.0.0.7", "172.16.4.7", "172.31.250.7", "192.168.50.7"))
            assertEquals(own, 253, AgentLink.searchCandidates(own, 24, emptyList()).size)
        // public addresses, Tailscale's 100.64/10, the ranges just outside 172.16/12, link-local, loopback
        for (own in listOf("8.8.8.8", "100.101.102.103", "172.15.0.7", "172.32.0.7", "169.254.3.4", "127.0.0.1", "192.169.0.7", "11.0.0.7"))
            assertEquals(own, emptyList<String>(), AgentLink.searchCandidates(own, 24, emptyList()))
        assertFalse(AgentLink.isPrivateIpv4("192.168.0.256"))
        assertFalse(AgentLink.isPrivateIpv4("10.0.0"))
        assertFalse(AgentLink.isPrivateIpv4("desk.lan"))
    }

    @Test
    fun aWiderSubnetIsSearchedOnlyAroundThePhone() {
        // a /16 (or /8) network: only the /24 around the phone's own address
        for (prefix in listOf(8, 16, 22)) {
            val c = AgentLink.searchCandidates("10.20.30.40", prefix, emptyList())
            assertEquals(253, c.size)
            assertTrue(c.all { it.startsWith("10.20.30.") })
        }
    }

    @Test
    fun aNarrowerSubnetIsSearchedAsItIs() {
        // 192.168.1.64/26: hosts .65 to .126, without the phone
        val c = AgentLink.searchCandidates("192.168.1.70", 26, listOf("192.168.0.200", "192.168.0.100"))
        assertEquals(61, c.size)
        assertEquals("192.168.1.100", c.first()) // a paired last number inside the subnet first; .200 is outside it
        assertTrue(c.all { it.substringAfterLast('.').toInt() in 65..126 })
        assertFalse("192.168.1.70" in c)
        assertEquals(listOf("192.168.1.130"), AgentLink.searchCandidates("192.168.1.129", 30, emptyList()))
        assertEquals(emptyList<String>(), AgentLink.searchCandidates("192.168.1.129", 31, emptyList()))
        assertEquals(emptyList<String>(), AgentLink.searchCandidates("192.168.1.129", 32, emptyList()))
    }

    @Test
    fun theWaitGrowsAfterMissesUpToTenMinutes() {
        assertEquals(listOf(45_000L, 45_000L, 90_000L, 180_000L, 360_000L, 600_000L, 600_000L),
            listOf(0, 1, 2, 3, 4, 5, 50).map { SearchBackOff.waitMs(it) })
    }

    /** Runs a search at [now] that found nothing (or found the computer) on [network]. */
    private fun SearchBackOff.search(network: String, now: Long, found: Boolean = false) {
        assertTrue(mayStart(network, now))
        started(now)
        finished(network, found)
    }

    @Test
    fun theBackOffStartsOverOnAnotherNetworkOrAfterAHit() {
        val b = SearchBackOff()
        val home = "192.168.0.111/24"
        val cafe = "10.1.2.3/24"
        var now = 1_000_000L
        b.search(home, now) // the first search: no wait
        // the waits after each further miss on the same network: 45 s, 90 s, 3 min, 6 min, then 10 minutes
        for (wait in listOf(45_000L, 90_000L, 180_000L, 360_000L, 600_000L, 600_000L)) {
            assertFalse(b.mayStart(home, now + wait - 1))
            now += wait
            b.search(home, now)
        }
        assertFalse(b.mayStart(home, now + 599_999))
        // another Wi-Fi: back to 45 s from the last search (never more often than that)
        assertFalse(b.mayStart(cafe, now + 44_999))
        now += 45_000
        b.search(cafe, now)
        now += 45_000
        b.search(cafe, now)
        assertFalse(b.mayStart(cafe, now + 89_999)) // two misses there: 90 s
        // a hit starts it over
        now += 90_000
        b.search(cafe, now, found = true)
        assertTrue(b.mayStart(cafe, now + 45_000))
        assertFalse(b.mayStart(cafe, now + 44_999))
        // misses counted on one network are not carried to the next: one miss back home waits 45 s
        now += 45_000
        b.search(home, now)
        assertTrue(b.mayStart(home, now + 45_000))
    }
}
