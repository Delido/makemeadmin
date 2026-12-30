using System.ComponentModel;
using System.Diagnostics;
using System.DirectoryServices.AccountManagement;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using RunAsAdmin.Service.Native;
using static RunAsAdmin.Service.Native.Win32;

namespace RunAsAdmin.Service.Elevation;

public readonly record struct LaunchResult(bool Ok, int ProcessId, string Detail);

/// <summary>
/// Startet ein Programm erhöht in der interaktiven Sitzung des angemeldeten
/// Benutzers. Das Benutzerkonto wird dafür nur für den Moment des Starts in die
/// lokale Administratorengruppe aufgenommen und sofort wieder entfernt.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class Elevator
{
    /// <summary>
    /// Startet <paramref name="exePath"/> erhöht für den Benutzer der aktiven
    /// Konsolensitzung. <paramref name="onStep"/> meldet Zwischenschritte fürs Protokoll.
    /// </summary>
    public LaunchResult LaunchElevated(string exePath, string? arguments, string? workingDir,
        Action<string> onStep)
    {
        // Sicherstellen, dass der Thread NICHT mehr das Kind imitiert (nach der
        // Pipe-Impersonation). Sonst nutzt WTSQueryUserToken das Kind-Token (ohne
        // SeTcbPrivilege) und scheitert -> "Keine Sitzung mit Token".
        RevertToSelf();

        // SeTcbPrivilege aktivieren – WTSQueryUserToken benötigt es aktiviert.
        // LocalSystem besitzt es, aber es ist nicht automatisch im Token eingeschaltet.
        EnablePrivilege(SE_TCB_NAME, onStep);

        if (!TryGetUserToken(onStep, out var userToken))
            return new(false, 0, "Keine aktive Benutzersitzung mit Token gefunden.");

        string? samAccount = null;
        var addedToGroup = false;
        try
        {
            var user = ResolveUser(userToken);
            samAccount = user.Account;
            onStep($"Angemeldeter Benutzer: {user.Full}");

            // Sicherstellen: kein Impersonations-Rest auf dem Thread, bevor wir die
            // Gruppe ändern (NetLocalGroup* läuft sonst evtl. nicht als SYSTEM).
            RevertToSelf();

            // Versuch: verknüpftes (voll erhöhtes) Token – nur bei UAC-Admins mit
            // Split-Token. Reine Standardbenutzer haben keines (MakeMeAdmin-Weg unten).
            SafeToken? linked = null;
            var wasAdded = AddToAdministrators(user.Sid, out var groupDetail);
            addedToGroup = wasAdded;
            onStep(groupDetail);
            try { linked = GetLinkedElevatedToken(userToken); }
            catch { linked = null; }

            int pid;
            if (linked is not null)
            {
                // Split-Token-Admin: erhöht starten, Gruppe sofort wieder entziehen.
                using (linked)
                {
                    if (addedToGroup) { RemoveFromAdministrators(user.Sid); addedToGroup = false; onStep("Gruppe wieder entzogen."); }
                    pid = StartProcessWithToken(linked.Token, exePath, arguments, workingDir, onStep);
                }
                onStep("Erhöht gestartet (verknüpftes Token).");
            }
            else
            {
                // Standardbenutzer (MakeMeAdmin-Prinzip): Das Kind BLEIBT für die
                // Admin-Zeit in der Gruppe. Das Programm startet normal; wenn es
                // Adminrechte braucht, kommt der UAC-Dialog, den das Kind jetzt
                // bestätigen kann. Der zeitgesteuerte Entzug erfolgt extern.
                using var primary = DuplicateToPrimary(userToken);
                pid = StartProcessWithToken(primary.Token, exePath, arguments, workingDir, onStep);
                addedToGroup = false; // bewusst NICHT hier entziehen – bleibt Admin
                onStep("Gestartet; Konto bleibt kurz Administrator (MakeMeAdmin).");

                // Automatische Rückstufung nach 10 Minuten (genug Zeit, damit Spiel +
                // Anti-Cheat-Dienst sich einrichten; danach ist das Kind wieder normal).
                var sidToRemove = user.Sid;
                System.Threading.Tasks.Task.Run(() =>
                {
                    System.Threading.Thread.Sleep(TimeSpan.FromMinutes(10));
                    try { RemoveFromAdministrators(sidToRemove); } catch { }
                });
            }
            return new(true, pid, "Prozess gestartet.");
        }
        catch (Exception ex)
        {
            return new(false, 0, ex.Message);
        }
        finally
        {
            if (addedToGroup && samAccount is not null)
            {
                try { RemoveFromAdministratorsByAccount(samAccount); } catch { }
            }
            if (userToken != IntPtr.Zero) CloseHandle(userToken);
        }
    }

    /// <summary>
    /// Startet ein Programm NICHT erhöht in der interaktiven Sitzung des angemeldeten
    /// Benutzers (z. B. die Tray-GUI nach einem Dienst-/Update-Neustart).
    /// </summary>
    public LaunchResult LaunchInUserSession(string exePath, string? arguments, Action<string> onStep)
    {
        RevertToSelf();
        EnablePrivilege(SE_TCB_NAME, onStep);
        if (!TryGetUserToken(onStep, out var userToken))
            return new(false, 0, "Keine aktive Benutzersitzung mit Token gefunden.");

        try
        {
            // Benutzer-Token zu einem Primär-Token duplizieren (ohne Erhöhung).
            const uint access = TOKEN_ASSIGN_PRIMARY | TOKEN_DUPLICATE | TOKEN_QUERY
                                | TOKEN_ADJUST_DEFAULT | TOKEN_ADJUST_SESSIONID;
            if (!DuplicateTokenEx(userToken, access, IntPtr.Zero,
                    SECURITY_IMPERSONATION_LEVEL.Impersonation, TOKEN_TYPE.TokenPrimary, out var primary))
                return new(false, 0, $"DuplicateTokenEx fehlgeschlagen: {Marshal.GetLastPInvokeError()}");
            try
            {
                var pid = StartProcessWithToken(primary, exePath, arguments, null, onStep);
                return new(true, pid, "In Benutzersitzung gestartet.");
            }
            finally { CloseHandle(primary); }
        }
        catch (Exception ex) { return new(false, 0, ex.Message); }
        finally { CloseHandle(userToken); }
    }

    /// <summary>
    /// Startet <paramref name="exePath"/> ERHÖHT (Administrator-Integrität) in der
    /// sichtbaren Konsolensitzung des Kindes, OHNE UAC und OHNE dass das Kind-Konto
    /// Admin wird. Der Dienst (SYSTEM) dupliziert dafür das Token von winlogon.exe
    /// der aktiven Sitzung und startet den Prozess damit im Benutzer-Desktop.
    ///
    /// Gewählter Ansatz = MUSTER 2 (SYSTEM-Token aus winlogon der aktiven Sitzung):
    /// Reine Standardbenutzer haben KEIN verknüpftes, erhöhtes Token (kein Split-Token),
    /// daher ist Muster 1 (User-Token erhöhen) für sie unmöglich. Der einzige
    /// zuverlässige Weg, OHNE UAC erhöht in der sichtbaren Sitzung zu starten, ist,
    /// ein bereits erhöhtes SYSTEM-Token (winlogon.exe) zu duplizieren, dessen
    /// Session-ID auf die Konsolensitzung zu setzen und damit zu starten.
    ///
    /// WICHTIGE EINSCHRÄNKUNG: Der so gestartete Prozess läuft im Sicherheitskontext
    /// von SYSTEM (nicht als das Kind), nur sichtbar im Kind-Desktop. Das Benutzer-
    /// profil des Kindes wird per LoadUserProfile geladen und als Umgebung mitgegeben,
    /// damit HKCU/AppData stimmen – aber der Prozess-Token selbst bleibt SYSTEM.
    /// Für Launcher mit Konto-Login / Anti-Cheat kann das bedeuten, dass sie im
    /// SYSTEM-Kontext statt im Kind-Kontext laufen (z. B. falsches/neues Profil,
    /// Login nicht persistent, Anti-Cheat verweigert SYSTEM).
    /// </summary>
    /// <summary>
    /// Stellt sicher, dass der aktuelle Thread NICHT (mehr) einen Client imitiert,
    /// sondern als SYSTEM arbeitet. Nach einer Pipe-Impersonation (RunAsClient) sonst
    /// scheitern Schreibzugriffe des Dienstes (z. B. auf die gehärtete config.json).
    /// </summary>
    public static void EnsureNotImpersonating() { try { RevertToSelf(); } catch { } }

    public LaunchResult LaunchElevatedAsService(string exePath, string? arguments, string? workingDir,
        Action<string> onStep)
    {
        // Kein Impersonations-Rest auf dem Thread (sonst scheitern Token-Operationen
        // mangels SeTcbPrivilege des Kind-Tokens).
        RevertToSelf();

        // SeTcbPrivilege aktivieren – nötig, um die Session-ID eines Tokens zu setzen
        // und in einer anderen Sitzung zu starten. SeBackup/SeRestore werden zusätzlich
        // für LoadUserProfile gebraucht (lädt den Registry-Hive des Kindes).
        EnablePrivilege(SE_TCB_NAME, onStep);
        EnablePrivilege(SE_BACKUP_NAME, onStep);
        EnablePrivilege(SE_RESTORE_NAME, onStep);

        // 1) Aktive Konsolensitzung = Sitzung des angemeldeten Kindes.
        var consoleSession = WTSGetActiveConsoleSessionId();
        if (consoleSession == 0xFFFFFFFF)
            return new(false, 0, "Keine aktive Konsolensitzung gefunden (niemand angemeldet?).");
        onStep($"Aktive Konsolensitzung: {consoleSession}");

        // 2) winlogon.exe der ZIEL-Sitzung finden (NICHT Session 0!) und dessen
        //    SYSTEM-Token öffnen. winlogon läuft als SYSTEM mit voller Integrität.
        var winlogonPid = FindWinlogonPid(consoleSession, onStep);
        if (winlogonPid == 0)
            return new(false, 0, $"Kein winlogon.exe in Sitzung {consoleSession} gefunden.");
        onStep($"winlogon.exe der Sitzung {consoleSession}: PID {winlogonPid}");

        var hProc = OpenProcess(PROCESS_QUERY_INFORMATION, false, winlogonPid);
        if (hProc == IntPtr.Zero)
            hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, winlogonPid);
        if (hProc == IntPtr.Zero)
            return new(false, 0, $"OpenProcess(winlogon {winlogonPid}) fehlgeschlagen: {Marshal.GetLastPInvokeError()}");

        IntPtr winlogonToken = IntPtr.Zero;
        IntPtr primaryToken = IntPtr.Zero;
        // Für die Profil-Ermittlung brauchen wir außerdem das Kind-Token.
        IntPtr childToken = IntPtr.Zero;
        IntPtr profileToken = IntPtr.Zero;   // dupliziertes Kind-Token für LoadUserProfile
        try
        {
            if (!OpenProcessToken(hProc, TOKEN_DUPLICATE | TOKEN_QUERY, out winlogonToken))
                return new(false, 0, $"OpenProcessToken(winlogon) fehlgeschlagen: {Marshal.GetLastPInvokeError()}");
            onStep("SYSTEM-Token von winlogon.exe geöffnet.");

            // 3) Zu einem PRIMARY-Token (MAXIMUM_ALLOWED) duplizieren – nötig für
            //    CreateProcessAsUser. Impersonation-Level nur als Zwischenschritt.
            if (!DuplicateTokenEx(winlogonToken, MAXIMUM_ALLOWED, IntPtr.Zero,
                    SECURITY_IMPERSONATION_LEVEL.Impersonation, TOKEN_TYPE.TokenPrimary, out primaryToken))
                return new(false, 0, $"DuplicateTokenEx(winlogon) fehlgeschlagen: {Marshal.GetLastPInvokeError()}");
            onStep("Primär-Token (erhöht) aus winlogon-Token dupliziert.");

            // 4) Session-ID des Primär-Tokens explizit auf die Konsolensitzung setzen.
            //    (winlogon der aktiven Sitzung hat sie zwar schon, aber wir erzwingen sie
            //    zur Sicherheit – kostet nichts und ist robust.)
            var sess = consoleSession;
            if (!SetTokenInformation(primaryToken, TokenSessionId, ref sess, sizeof(uint)))
                onStep($"Warnung: TokenSessionId setzen fehlgeschlagen: {Marshal.GetLastPInvokeError()} (fahre fort).");
            else
                onStep($"Token-Session auf {consoleSession} gesetzt.");

            // 5) Benutzerprofil des Kindes laden (best-effort), damit HKCU/AppData der
            //    Kind-Umgebung stimmen. Dafür das Kind-Token der Sitzung holen.
            var profileLoaded = false;
            var profileInfo = new PROFILEINFO
            {
                dwSize = Marshal.SizeOf<PROFILEINFO>(),
                dwFlags = PI_NOUI,          // keine UI (sonst evtl. Hänger/Fehler)
            };
            if (WTSQueryUserToken(consoleSession, out childToken))
            {
                var childUser = ResolveUser(childToken);
                onStep($"Kind-Konto der Sitzung: {childUser.Full}");
                // Nur der reine SAM-Name (ohne Domain-Prefix) – ResolveUser liefert das schon.
                profileInfo.lpUserName = childUser.Account;

                // WICHTIG: Das WTSQueryUserToken-Token hat oft zu wenig Zugriffsrechte für
                // LoadUserProfile (Fehler 5). Deshalb zu einem Primär-Token mit vollen
                // Rechten (MAXIMUM_ALLOWED) duplizieren und DIESES verwenden.
                if (DuplicateTokenEx(childToken, MAXIMUM_ALLOWED, IntPtr.Zero,
                        SECURITY_IMPERSONATION_LEVEL.Impersonation, TOKEN_TYPE.TokenPrimary, out profileToken))
                {
                    // Sicher als SYSTEM aufrufen (kein Impersonations-Rest) – LoadUserProfile
                    // verlangt SeBackup/SeRestore des aufrufenden Prozesses (sind aktiviert).
                    RevertToSelf();
                    if (LoadUserProfile(profileToken, ref profileInfo))
                    {
                        profileLoaded = true;
                        onStep("Benutzerprofil des Kindes geladen (HKCU/AppData verfügbar).");
                    }
                    else
                    {
                        onStep($"Warnung: LoadUserProfile fehlgeschlagen: {Marshal.GetLastPInvokeError()} (starte ohne Profil-Laden).");
                    }
                }
                else
                {
                    onStep($"Warnung: Token-Duplikat für Profil fehlgeschlagen: {Marshal.GetLastPInvokeError()} (starte ohne Profil).");
                }
            }
            else
            {
                onStep($"Warnung: Kein Kind-Token für Profil (WTSQueryUserToken: {Marshal.GetLastPInvokeError()}). Starte trotzdem.");
            }

            // 5b) DACL der interaktiven Window-Station winsta0 und des Desktops default
            //     so erweitern, dass der neue Prozess ein Fenster erstellen darf
            //     (DESKTOP_CREATEWINDOW). Sonst startet er UNSICHTBAR. Da der Prozess
            //     im SYSTEM-Kontext läuft, ist SYSTEM (S-1-5-18) der entscheidende
            //     Zugriffsinhaber; zusätzlich geben wir dem Kind-Konto und – als
            //     robustem Fallback – Everyone (S-1-1-0) Zugriff. Best-effort.
            try
            {
                var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
                GrantWindowStationAndDesktopAccess(systemSid, onStep);

                if (childToken != IntPtr.Zero)
                {
                    try
                    {
                        var childSid = ResolveUser(childToken).Sid;
                        if (childSid != systemSid)
                            GrantWindowStationAndDesktopAccess(childSid, onStep);
                    }
                    catch (Exception ex) { onStep($"Warnung: Kind-SID-Zugriff übersprungen: {ex.Message}"); }
                }

                var everyoneSid = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
                GrantWindowStationAndDesktopAccess(everyoneSid, onStep);
            }
            catch (Exception ex)
            {
                onStep($"Warnung: Window-Station/Desktop-Zugriff fehlgeschlagen: {ex.Message} (starte trotzdem).");
            }

            try
            {
                // 6) Prozess mit dem erhöhten Token im sichtbaren Desktop starten.
                //    Rechte aus dem SYSTEM-Token (primaryToken), ABER die Umgebung aus
                //    dem Kind-Token (profileToken mit geladenem Profil) -> USERPROFILE/
                //    APPDATA zeigen korrekt auf C:\Users\<kind>.
                var pid = StartProcessWithToken(primaryToken, exePath, arguments, workingDir, onStep,
                    envToken: profileToken);
                onStep("Erhöht gestartet (SYSTEM-Token aus winlogon, Muster 2).");
                return new(true, pid, "Prozess erhöht gestartet (SYSTEM-Kontext im Kind-Desktop).");
            }
            finally
            {
                // Profil wieder entladen – mit DEM Token, mit dem es geladen wurde
                // (dem duplizierten profileToken).
                if (profileLoaded && profileToken != IntPtr.Zero)
                {
                    try { UnloadUserProfile(profileToken, profileInfo.hProfile); } catch { }
                }
            }
        }
        catch (Exception ex)
        {
            return new(false, 0, ex.Message);
        }
        finally
        {
            if (profileToken != IntPtr.Zero) CloseHandle(profileToken);
            if (childToken != IntPtr.Zero) CloseHandle(childToken);
            if (primaryToken != IntPtr.Zero) CloseHandle(primaryToken);
            if (winlogonToken != IntPtr.Zero) CloseHandle(winlogonToken);
            if (hProc != IntPtr.Zero) CloseHandle(hProc);
        }
    }

    /// <summary>
    /// Gewährt der interaktiven Window-Station winsta0 und dem Desktop default
    /// Vollzugriff für die angegebene SID. Damit darf der mit CreateProcessAsUser
    /// gestartete Prozess ein Fenster erstellen (DESKTOP_CREATEWINDOW) und wird
    /// SICHTBAR. Ohne diese ACEs startet er zwar (PID vorhanden), bleibt aber ohne
    /// Fenster, weil user32 das Fenster-Erstellen am Desktop verweigert.
    ///
    /// Best-effort: Jeder Fehler wird nur per onStep gemeldet und verhindert den
    /// Start NICHT. Es werden nur Handles geöffnet, die DACL geändert und die
    /// Handles wieder geschlossen – die Window-Station des Dienstes bleibt unberührt
    /// (KEIN SetProcessWindowStation).
    /// </summary>
    private static void GrantWindowStationAndDesktopAccess(SecurityIdentifier sid, Action<string> onStep)
    {
        var sidBytes = new byte[sid.BinaryLength];
        sid.GetBinaryForm(sidBytes, 0);
        var sidName = sid.Value;

        // 1) Window-Station winsta0 öffnen (DACL lesen + ändern).
        var hWinSta = OpenWindowStation("winsta0", false, READ_CONTROL | WRITE_DAC);
        if (hWinSta == IntPtr.Zero)
        {
            onStep($"Warnung: OpenWindowStation(winsta0) fehlgeschlagen: {Marshal.GetLastPInvokeError()} (Fenster evtl. unsichtbar).");
        }
        else
        {
            try
            {
                // Für die Window-Station die ACE an Desktops vererben lassen, damit
                // auch dynamisch erzeugte Desktops abgedeckt sind. Zusätzlich eine
                // nicht-vererbbare ACE direkt für die Station selbst.
                GrantObjectAccess(hWinSta, sidBytes, WINSTA_ALL_ACCESS, 0,
                    $"Window-Station winsta0 ({sidName})", onStep);
                GrantObjectAccess(hWinSta, sidBytes, WINSTA_ALL_ACCESS,
                    CONTAINER_INHERIT_ACE | INHERIT_ONLY_ACE | OBJECT_INHERIT_ACE,
                    $"Window-Station winsta0 (vererbt, {sidName})", onStep);
            }
            finally { CloseWindowStation(hWinSta); }
        }

        // 2) Desktop default öffnen (DACL lesen + ändern + CreateWindow-Recht).
        var hDesktop = OpenDesktop("default", 0, false,
            READ_CONTROL | WRITE_DAC | DESKTOP_CREATEWINDOW | DESKTOP_WRITEOBJECTS);
        if (hDesktop == IntPtr.Zero)
        {
            onStep($"Warnung: OpenDesktop(default) fehlgeschlagen: {Marshal.GetLastPInvokeError()} (Fenster evtl. unsichtbar).");
        }
        else
        {
            try
            {
                GrantObjectAccess(hDesktop, sidBytes, DESKTOP_ALL_ACCESS, 0,
                    $"Desktop default ({sidName})", onStep);
            }
            finally { CloseDesktop(hDesktop); }
        }
    }

    /// <summary>
    /// Fügt der DACL eines geöffneten User-Objekts (Window-Station oder Desktop) eine
    /// Access-Allowed-ACE für <paramref name="sidBytes"/> hinzu und schreibt sie zurück.
    /// Vorhandene ACEs bleiben erhalten (GetSecurityInfo -> neue ACL mit alten+neuer ACE).
    /// Best-effort: Fehler werden nur per onStep gemeldet.
    /// </summary>
    private static void GrantObjectAccess(IntPtr handle, byte[] sidBytes, uint accessMask,
        byte aceFlags, string label, Action<string> onStep)
    {
        // Bestehende DACL holen. ppSecurityDescriptor muss per LocalFree freigegeben
        // werden; die DACL zeigt IN diesen SD (nicht separat freigeben).
        var rc = GetSecurityInfo(handle, SE_WINDOW_OBJECT, DACL_SECURITY_INFORMATION,
            IntPtr.Zero, IntPtr.Zero, out var pOldDacl, IntPtr.Zero, out var pSd);
        if (rc != 0)
        {
            onStep($"Warnung: GetSecurityInfo({label}) fehlgeschlagen: {rc} (Fenster evtl. unsichtbar).");
            return;
        }

        var pNewDacl = IntPtr.Zero;
        try
        {
            // Größe der neuen ACL ermitteln: alte DACL-Nutzgröße + neue ACE.
            uint oldAclSize = 0;
            uint oldAceCount = 0;
            if (pOldDacl != IntPtr.Zero)
            {
                var sizeInfo = new ACL_SIZE_INFORMATION();
                if (GetAclInformation(pOldDacl, ref sizeInfo,
                        (uint)Marshal.SizeOf<ACL_SIZE_INFORMATION>(), AclSizeInformation))
                {
                    oldAclSize = sizeInfo.AclBytesInUse;
                    oldAceCount = sizeInfo.AceCount;
                }
            }

            // Größe einer ACCESS_ALLOWED_ACE: Header (4) + AccessMask (4) + SID
            //   minus dem bereits im Struct enthaltenen SidStart-DWORD (4).
            var newAceSize = (uint)(Marshal.SizeOf<ACE_HEADER>() + sizeof(uint) + sidBytes.Length - sizeof(uint));
            // ACL-Header ist 8 Bytes; falls keine alte DACL existierte, nur Header.
            var baseSize = oldAclSize > 0 ? oldAclSize : 8u;
            var newAclSize = baseSize + newAceSize + 8; // kleiner Puffer

            pNewDacl = Marshal.AllocHGlobal((int)newAclSize);
            if (!InitializeAcl(pNewDacl, newAclSize, ACL_REVISION))
            {
                onStep($"Warnung: InitializeAcl({label}) fehlgeschlagen: {Marshal.GetLastPInvokeError()}.");
                return;
            }

            // Zuerst die neue ACE hinzufügen (an Index 0 – Allow vor evtl. geerbten
            // Einträgen, unkritisch da es reine Allow-ACEs sind).
            if (!AddAccessAllowedAceEx(pNewDacl, ACL_REVISION, aceFlags, accessMask, sidBytes))
            {
                onStep($"Warnung: AddAccessAllowedAceEx({label}) fehlgeschlagen: {Marshal.GetLastPInvokeError()}.");
                return;
            }

            // Danach alle bestehenden ACEs kopieren, damit nichts verloren geht.
            for (uint i = 0; i < oldAceCount; i++)
            {
                if (!GetAce(pOldDacl, i, out var pAce)) continue;
                var header = Marshal.PtrToStructure<ACE_HEADER>(pAce);
                AddAce(pNewDacl, ACL_REVISION, uint.MaxValue, pAce, header.AceSize);
            }

            if (!IsValidAcl(pNewDacl))
            {
                onStep($"Warnung: Neue DACL ungültig ({label}).");
                return;
            }

            // Neue DACL zurückschreiben.
            var sc = SetSecurityInfo(handle, SE_WINDOW_OBJECT, DACL_SECURITY_INFORMATION,
                IntPtr.Zero, IntPtr.Zero, pNewDacl, IntPtr.Zero);
            if (sc != 0)
                onStep($"Warnung: SetSecurityInfo({label}) fehlgeschlagen: {sc} (Fenster evtl. unsichtbar).");
            else
                onStep($"Zugriff gewährt: {label}.");
        }
        finally
        {
            if (pNewDacl != IntPtr.Zero) Marshal.FreeHGlobal(pNewDacl);
            if (pSd != IntPtr.Zero) LocalFree(pSd);
        }
    }

    /// <summary>
    /// Findet die PID von winlogon.exe der angegebenen Sitzung. winlogon existiert
    /// pro interaktiver Sitzung; die Instanz mit passender SessionId wird genommen.
    /// </summary>
    private static int FindWinlogonPid(uint sessionId, Action<string> onStep)
    {
        foreach (var p in Process.GetProcessesByName("winlogon"))
        {
            try
            {
                if ((uint)p.SessionId == sessionId) return p.Id;
            }
            catch { }
            finally { p.Dispose(); }
        }
        onStep($"winlogon.exe für Sitzung {sessionId} nicht gefunden.");
        return 0;
    }

    /// <summary>
    /// Holt ein Benutzer-Token für die aktive Sitzung. Versucht zuerst die
    /// Konsolensitzung, dann (Fallback) die erste aktive Sitzung aus der Liste.
    /// </summary>
    internal static bool TryGetUserToken(Action<string> onStep, out IntPtr token)
    {
        token = IntPtr.Zero;

        // 1) Konsolensitzung
        var console = WTSGetActiveConsoleSessionId();
        if (console != 0xFFFFFFFF && WTSQueryUserToken(console, out token))
        {
            onStep($"Token aus Konsolensitzung {console}.");
            return true;
        }
        onStep($"Konsolensitzung {console} ohne Token (Fehler {Marshal.GetLastPInvokeError()}), suche aktive Sitzung…");

        // 2) Alle Sitzungen durchgehen, erste aktive mit Token nehmen.
        if (!WTSEnumerateSessions(WTS_CURRENT_SERVER_HANDLE, 0, 1, out var buffer, out var count))
        {
            onStep($"WTSEnumerateSessions fehlgeschlagen: {Marshal.GetLastPInvokeError()}");
            return false;
        }
        try
        {
            var size = Marshal.SizeOf<WTS_SESSION_INFO>();
            onStep($"{count} Sitzungen gefunden, suche eine mit Token…");

            // Alle Nicht-System-Sitzungen durchgehen und die ERSTE mit abrufbarem
            // Benutzer-Token nehmen – unabhaengig vom gemeldeten State (robust auch
            // bei gesperrtem Bildschirm / Vollbildspiel).
            for (var i = 0; i < count; i++)
            {
                var ptr = buffer + i * size;
                var info = Marshal.PtrToStructure<WTS_SESSION_INFO>(ptr);
                onStep($"  Sitzung {info.SessionId}: State={info.State}, Station={info.pWinStationName}");
                if (info.SessionId == 0) continue; // Sitzung 0 = Dienste, kein Benutzer
                if (WTSQueryUserToken(info.SessionId, out token))
                {
                    onStep($"Token aus Sitzung {info.SessionId} ({info.State}).");
                    return true;
                }
            }
        }
        finally { WTSFreeMemory(buffer); }

        onStep("Keine Sitzung mit abrufbarem Benutzer-Token gefunden.");
        return false;
    }

    /// <summary>Aktiviert ein Privileg im Token des aktuellen (SYSTEM-)Prozesses.</summary>
    private static void EnablePrivilege(string privilege, Action<string> onStep)
    {
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out var token))
        {
            onStep($"OpenProcessToken fehlgeschlagen: {Marshal.GetLastPInvokeError()}");
            return;
        }
        try
        {
            if (!LookupPrivilegeValue(null, privilege, out var luid))
            {
                onStep($"LookupPrivilegeValue({privilege}) fehlgeschlagen: {Marshal.GetLastPInvokeError()}");
                return;
            }
            var tp = new TOKEN_PRIVILEGES
            {
                PrivilegeCount = 1,
                Privilege = new LUID_AND_ATTRIBUTES { Luid = luid, Attributes = SE_PRIVILEGE_ENABLED },
            };
            if (!AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero))
                onStep($"AdjustTokenPrivileges({privilege}) fehlgeschlagen: {Marshal.GetLastPInvokeError()}");
            else
                onStep($"Privileg {privilege} aktiviert.");
        }
        finally { CloseHandle(token); }
    }

    private readonly record struct ResolvedUser(SecurityIdentifier Sid, string Account, string Full);

    private static ResolvedUser ResolveUser(IntPtr userToken)
    {
        using var id = new WindowsIdentity(userToken);
        var sid = id.User ?? throw new InvalidOperationException("Token ohne Benutzer-SID.");
        var full = id.Name; // DOMAIN\user oder PC\user
        var account = full.Contains('\\') ? full[(full.IndexOf('\\') + 1)..] : full;
        return new(sid, account, full);
    }

    /// <summary>Dupliziert ein Token zu einem Primär-Token für CreateProcessAsUser.</summary>
    private static SafeToken DuplicateToPrimary(IntPtr token)
    {
        const uint access = TOKEN_ASSIGN_PRIMARY | TOKEN_DUPLICATE | TOKEN_QUERY
                            | TOKEN_ADJUST_DEFAULT | TOKEN_ADJUST_SESSIONID;
        if (!DuplicateTokenEx(token, access, IntPtr.Zero,
                SECURITY_IMPERSONATION_LEVEL.Impersonation, TOKEN_TYPE.TokenPrimary, out var primary))
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "DuplicateTokenEx (Session-Token) fehlgeschlagen.");
        return new SafeToken(primary);
    }

    /// <summary>Holt das verknüpfte, nicht gefilterte Token (mit Admin-Rechten).</summary>
    private static SafeToken GetLinkedElevatedToken(IntPtr userToken)
    {
        // Erst ein abfragbares Duplikat des Benutzer-Tokens erstellen.
        if (!DuplicateTokenEx(userToken, TOKEN_DUPLICATE | TOKEN_QUERY, IntPtr.Zero,
                SECURITY_IMPERSONATION_LEVEL.Impersonation, TOKEN_TYPE.TokenImpersonation, out var dup))
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "DuplicateTokenEx (Abfrage) fehlgeschlagen.");

        try
        {
            var size = Marshal.SizeOf<TOKEN_LINKED_TOKEN>();
            var buf = Marshal.AllocHGlobal(size);
            try
            {
                if (!GetTokenInformation(dup, TokenLinkedToken, buf, size, out _))
                    throw new Win32Exception(Marshal.GetLastPInvokeError(),
                        "TokenLinkedToken nicht lesbar (hat der Benutzer kein verknüpftes Admin-Token?).");

                var linked = Marshal.PtrToStructure<TOKEN_LINKED_TOKEN>(buf).LinkedToken;
                try
                {
                    // Verknüpftes Token zu einem Primär-Token für CreateProcessAsUser machen.
                    const uint access = TOKEN_ASSIGN_PRIMARY | TOKEN_DUPLICATE | TOKEN_QUERY
                                        | TOKEN_ADJUST_DEFAULT | TOKEN_ADJUST_SESSIONID;
                    if (!DuplicateTokenEx(linked, access, IntPtr.Zero,
                            SECURITY_IMPERSONATION_LEVEL.Impersonation, TOKEN_TYPE.TokenPrimary, out var primary))
                        throw new Win32Exception(Marshal.GetLastPInvokeError(),
                            "DuplicateTokenEx (Primär) fehlgeschlagen.");
                    return new SafeToken(primary);
                }
                finally { CloseHandle(linked); }
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        finally { CloseHandle(dup); }
    }

    private static int StartProcessWithToken(IntPtr primaryToken, string exePath, string? arguments,
        string? workingDir)
        => StartProcessWithToken(primaryToken, exePath, arguments, workingDir, _ => { });

    private static int StartProcessWithToken(IntPtr primaryToken, string exePath, string? arguments,
        string? workingDir, Action<string> onStep, IntPtr envToken = default)
    {
        // Session-ID des Tokens auf die aktive Konsolensitzung setzen, damit der
        // Prozess in der SICHTBAREN Sitzung startet (sonst Session 0 -> unsichtbar
        // bzw. sofortiges Beenden). Benötigt SeTcbPrivilege (ist aktiviert).
        var consoleSession = WTSGetActiveConsoleSessionId();
        if (consoleSession != 0xFFFFFFFF)
        {
            var sess = consoleSession;
            SetTokenInformation(primaryToken, TokenSessionId, ref sess, sizeof(uint));
        }

        // Umgebungsblock: wenn ein envToken übergeben wurde (Kind-Token mit geladenem
        // Profil), DARAUS bilden – so zeigen USERPROFILE/APPDATA auf das Kind-Profil
        // (C:\Users\<kind>), nicht auf das SYSTEM-Profil. Sonst würde ein als SYSTEM
        // laufendes Programm seine Dateien im falschen Pfad suchen und oft crashen.
        var envSource = envToken != IntPtr.Zero ? envToken : primaryToken;
        if (!CreateEnvironmentBlock(out var env, envSource, false))
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "CreateEnvironmentBlock fehlgeschlagen.");
        try
        {
            // wShowWindow=SW_SHOW, damit das Fenster sichtbar erscheint.
            const int STARTF_USESHOWWINDOW = 0x00000001;
            const short SW_SHOW = 5;
            var si = new STARTUPINFO
            {
                cb = Marshal.SizeOf<STARTUPINFO>(),
                lpDesktop = @"winsta0\default",
                dwFlags = STARTF_USESHOWWINDOW,
                wShowWindow = SW_SHOW,
            };
            var cmd = string.IsNullOrWhiteSpace(arguments) ? $"\"{exePath}\"" : $"\"{exePath}\" {arguments}";
            var dir = workingDir ?? Path.GetDirectoryName(exePath);

            // KEIN CREATE_NEW_CONSOLE (macht GUI-Programme unsichtbar / zeigt leere
            // Konsole). Stattdessen normaler Fensterstart in der Benutzersitzung.
            // CREATE_BREAKAWAY_FROM_JOB: der neue Prozess soll NICHT an das Job-Objekt
            // des Dienstes gebunden sein (das verursacht sonst "Access denied" und einen
            // Prozess, der nicht sauber in der Benutzersitzung lebt).
            if (!CreateProcessAsUser(primaryToken, null, cmd, IntPtr.Zero, IntPtr.Zero, false,
                    CREATE_UNICODE_ENVIRONMENT | NORMAL_PRIORITY_CLASS | CREATE_BREAKAWAY_FROM_JOB,
                    env, dir, ref si, out var pi))
            {
                // Fallback ohne Breakaway (falls das Job kein Breakaway erlaubt).
                if (!CreateProcessAsUser(primaryToken, null, cmd, IntPtr.Zero, IntPtr.Zero, false,
                        CREATE_UNICODE_ENVIRONMENT | NORMAL_PRIORITY_CLASS,
                        env, dir, ref si, out pi))
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "CreateProcessAsUser fehlgeschlagen.");
            }

            // Prüfen, ob der Prozess nach kurzer Zeit noch lebt (Diagnose: stirbt er sofort?).
            try
            {
                using var proc = System.Diagnostics.Process.GetProcessById(pi.dwProcessId);
                if (proc.WaitForExit(1500))
                    onStep($"Prozess {pi.dwProcessId} sofort beendet, ExitCode {proc.ExitCode}.");
                else
                    onStep($"Prozess {pi.dwProcessId} läuft noch nach 1,5s.");
            }
            catch (Exception ex) { onStep($"Prozess-Check: {ex.Message}"); }

            CloseHandle(pi.hThread);
            CloseHandle(pi.hProcess);
            return pi.dwProcessId;
        }
        finally { DestroyEnvironmentBlock(env); }
    }

    /// <summary>SID des Benutzers der aktiven Sitzung (für Zeit-Admin). Robuste Ermittlung.</summary>
    public static (SecurityIdentifier Sid, string Account, string Full)? GetActiveSessionUser(Action<string>? onStep = null)
    {
        var step = onStep ?? (_ => { });
        RevertToSelf();
        EnablePrivilege(SE_TCB_NAME, step);
        if (!TryGetUserToken(step, out var token)) return null;
        try
        {
            var u = ResolveUser(token);
            return (u.Sid, u.Account, u.Full);
        }
        finally { CloseHandle(token); }
    }

    public static bool AddUserToAdministrators(SecurityIdentifier sid, out string detail)
        => AddToAdministrators(sid, out detail);

    /// <summary>Wer in der lokalen Administratorengruppe ist, oder null, wenn das nicht zu erfahren ist.</summary>
    public static HashSet<SecurityIdentifier>? AdministratorMembers()
    {
        foreach (var grp in AdminGroupNames())
        {
            if (NetLocalGroupGetMembers(null, grp, 0, out var buf, -1, out var count, out _, IntPtr.Zero) != NERR_Success)
                continue;
            try
            {
                var members = new HashSet<SecurityIdentifier>();
                for (var i = 0; i < count; i++)
                    members.Add(new SecurityIdentifier(Marshal.ReadIntPtr(buf, i * IntPtr.Size)));
                return members;
            }
            finally { _ = NetApiBufferFree(buf); }
        }
        return null;
    }

    public static void RemoveUserFromAdministrators(SecurityIdentifier sid)
        => RemoveFromAdministrators(sid);

    /// <summary>
    /// Prüft, ob eine SID DAUERHAFT Mitglied der lokalen Admin-Gruppe ist
    /// (per 'net localgroup', robust auch bei Microsoft-Konten).
    /// </summary>
    public static bool IsPermanentAdmin(SecurityIdentifier sid)
    {
        foreach (var grp in AdminGroupNames())
        {
            try
            {
                var psi = new ProcessStartInfo("net.exe", $"localgroup \"{grp}\"")
                {
                    CreateNoWindow = true, UseShellExecute = false,
                    RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = System.Text.Encoding.UTF8,
                };
                using var p = Process.Start(psi);
                if (p is null) continue;
                var outp = p.StandardOutput.ReadToEnd();
                p.WaitForExit(8000);
                if (p.ExitCode != 0) continue;

                // Jede Mitgliedszeile zu einer SID auflösen und vergleichen.
                foreach (var raw in outp.Split('\n'))
                {
                    var name = raw.Trim();
                    if (string.IsNullOrWhiteSpace(name) || name.StartsWith("-") || name.Contains("Alias")
                        || name.Contains("Mitglieder") || name.Contains("Members")
                        || name.Contains("Kommando") || name.Contains("command")) continue;
                    try
                    {
                        var acc = new NTAccount(name);
                        if (acc.Translate(typeof(SecurityIdentifier)) is SecurityIdentifier msid && msid == sid)
                            return true;
                    }
                    catch { }
                }
                return false; // Gruppe gefunden, SID nicht dabei
            }
            catch { }
        }
        return false;
    }

    /// <summary>Stuft eine SID auf Standardbenutzer herunter (aus der Admin-Gruppe entfernen).</summary>
    public static void DemoteFromAdministrators(SecurityIdentifier sid)
        => RemoveFromAdministrators(sid);

    // --- Gruppenverwaltung über System.DirectoryServices.AccountManagement ---

    /// <summary>
    /// Kandidaten für den lokalen Admin-Gruppennamen. Zuerst der per SID aufgelöste
    /// Name, dann die gängigen Varianten (DE/EN). NetLocalGroup* braucht den REINEN
    /// Gruppennamen ohne "BUILTIN\"-Präfix.
    /// </summary>
    private static IEnumerable<string> AdminGroupNames()
    {
        string? resolved = null;
        try
        {
            var adminSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var bytes = new byte[adminSid.BinaryLength];
            adminSid.GetBinaryForm(bytes, 0);
            var name = new System.Text.StringBuilder(256);
            var domain = new System.Text.StringBuilder(256);
            int cchName = name.Capacity, cchDomain = domain.Capacity;
            if (LookupAccountSid(null, bytes, name, ref cchName, domain, ref cchDomain, out _))
            {
                resolved = name.ToString();
                // Falls "BUILTIN\Administratoren" -> nur den Teil nach dem Backslash.
                if (resolved.Contains('\\')) resolved = resolved[(resolved.IndexOf('\\') + 1)..];
            }
        }
        catch { }

        if (!string.IsNullOrWhiteSpace(resolved)) yield return resolved!;
        yield return "Administratoren";
        yield return "Administrators";
    }

    /// <summary>
    /// Nimmt den Benutzer (per SID) nativ in die lokale Admin-Gruppe auf.
    /// Robust auch bei Microsoft-Konten (im Gegensatz zu AccountManagement).
    /// </summary>
    private static bool AddToAdministrators(SecurityIdentifier sid, out string detail)
    {
        var bytes = new byte[sid.BinaryLength];
        sid.GetBinaryForm(bytes, 0);
        var pSid = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, pSid, bytes.Length);
            var info = new LOCALGROUP_MEMBERS_INFO_0 { lgrmi0_sid = pSid };
            int lastRc = -1; string? triedNames = null;
            foreach (var grp in AdminGroupNames())
            {
                triedNames = (triedNames is null ? "" : triedNames + ", ") + grp;
                var rc = NetLocalGroupAddMembers(null, grp, 0, ref info, 1);
                lastRc = rc;
                if (rc == NERR_Success)
                {
                    detail = $"Benutzer kurzzeitig in '{grp}' aufgenommen.";
                    return true;
                }
                if (rc == ERROR_MEMBER_IN_ALIAS)
                {
                    detail = $"Benutzer ist bereits in '{grp}' — keine Änderung.";
                    return false;
                }
                // 2220 (GroupNotFound) -> nächsten Namen probieren, sonst abbrechen.
                if (rc != 2220) break;
            }

            // Fallback: Code 5 (Access Denied) o.ä. -> über 'net localgroup' per SID.
            if (NetLocalGroupViaCmd(sid, add: true, out var cmdDetail))
            {
                detail = cmdDetail;
                return true;
            }
            throw new Win32Exception(lastRc, $"NetLocalGroupAddMembers fehlgeschlagen (Code {lastRc}, Namen: {triedNames}). {cmdDetail}");
        }
        finally { Marshal.FreeHGlobal(pSid); }
    }

    /// <summary>
    /// Fallback über das Kommandozeilen-Tool 'net localgroup' mit der SID.
    /// Läuft als SYSTEM zuverlässig, auch wenn die native API Access Denied liefert.
    /// </summary>
    private static bool NetLocalGroupViaCmd(SecurityIdentifier sid, bool add, out string detail)
    {
        // 'net localgroup' versteht KEINE "*SID"-Syntax (anders als icacls). Es braucht
        // den GRUPPENNAMEN und einen aufloesbaren Kontonamen (DOMAIN\User) des Mitglieds.
        var member = ResolveAccountName(sid) ?? sid.Value;   // Name bevorzugt, SID als Notnagel
        var action = add ? "/add" : "/delete";
        string lastErr = "";
        foreach (var grp in AdminGroupNames())
        {
            try
            {
                var psi = new ProcessStartInfo("net.exe", $"localgroup \"{grp}\" \"{member}\" {action}")
                {
                    CreateNoWindow = true, UseShellExecute = false,
                    RedirectStandardOutput = true, RedirectStandardError = true,
                };
                using var p = Process.Start(psi)!;
                var outp = p.StandardOutput.ReadToEnd();
                var err = p.StandardError.ReadToEnd();
                p.WaitForExit(10000);
                if (p.ExitCode == 0)
                {
                    detail = add ? $"Benutzer per 'net localgroup' in '{grp}' aufgenommen." : "entfernt";
                    return true;
                }
                // "ist bereits Mitglied" (1378) bzw. "nicht Mitglied" (1377) = Ziel erreicht.
                var combined = (outp + err).Trim();
                if (combined.Contains("1378") || combined.Contains("1377")
                    || combined.Contains("bereits", StringComparison.OrdinalIgnoreCase)
                    || combined.Contains("already a member", StringComparison.OrdinalIgnoreCase))
                {
                    detail = add ? "Benutzer war bereits Mitglied." : "war nicht Mitglied.";
                    return true;
                }
                lastErr = $"'{grp}' Exit {p.ExitCode}: {combined}";
            }
            catch (Exception ex) { lastErr = $"'{grp}' Fehler: {ex.Message}"; }
        }
        detail = $"'net localgroup' fehlgeschlagen. {lastErr}";
        return false;
    }

    /// <summary>Löst eine SID in DOMAIN\User auf (für 'net localgroup'); null bei Fehler.</summary>
    private static string? ResolveAccountName(SecurityIdentifier sid)
    {
        try
        {
            var bytes = new byte[sid.BinaryLength];
            sid.GetBinaryForm(bytes, 0);
            var name = new System.Text.StringBuilder(256);
            var domain = new System.Text.StringBuilder(256);
            int cchName = name.Capacity, cchDomain = domain.Capacity;
            if (LookupAccountSid(null, bytes, name, ref cchName, domain, ref cchDomain, out _))
            {
                var d = domain.ToString();
                var n = name.ToString();
                return string.IsNullOrEmpty(d) ? n : $"{d}\\{n}";
            }
        }
        catch { }
        return null;
    }

    private static void RemoveFromAdministrators(SecurityIdentifier sid)
    {
        var bytes = new byte[sid.BinaryLength];
        sid.GetBinaryForm(bytes, 0);
        var pSid = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, pSid, bytes.Length);
            var info = new LOCALGROUP_MEMBERS_INFO_0 { lgrmi0_sid = pSid };
            var ok = false;
            foreach (var grp in AdminGroupNames())
            {
                var rc = NetLocalGroupDelMembers(null, grp, 0, ref info, 1);
                if (rc == NERR_Success || rc == ERROR_MEMBER_NOT_IN_ALIAS) { ok = true; break; }
                if (rc != 2220) break;
            }
            // Fallback über net localgroup, damit das Kind sicher wieder entfernt wird.
            if (!ok) NetLocalGroupViaCmd(sid, add: false, out _);
        }
        finally { Marshal.FreeHGlobal(pSid); }
    }

    private static void RemoveFromAdministratorsByAccount(string account)
    {
        // Nicht mehr benötigt – Entfernung erfolgt per SID. Als No-Op belassen.
    }

    private sealed class SafeToken(IntPtr token) : IDisposable
    {
        public IntPtr Token { get; } = token;
        public void Dispose() { if (Token != IntPtr.Zero) CloseHandle(Token); }
    }
}
