# ShelfCheck für Jellyfin

ShelfCheck prüft Film-, Serien- und gemischte Bibliotheken direkt über die im Server hinterlegten Dateisystempfade. Auch Ordner ohne Jellyfin-Eintrag erscheinen im Bericht. Der Dateibestandsscan liest ausschließlich die Medienablage. Seinen letzten vollständigen Bericht speichert das Plugin im Jellyfin-Datenverzeichnis unter `shelfcheck/report.json`. Der Datumsabgleich ist eine eigene Funktion im Admin-Dashboard.

## Installation

Gebaut für Jellyfin Server **12.4** und .NET 10.

1. Im Admin-Dashboard **Plugins → Repositorys** öffnen und ein Repository namens **ShelfCheck** hinzufügen.
2. Diese Katalog-URL eintragen:

   ```text
   https://raw.githubusercontent.com/brudertomate/jellyfin-plugin-shelfcheck/main/manifest.json
   ```

3. Im Plugin-Katalog **ShelfCheck** installieren und Jellyfin neu starten.
4. Die Plugin-Seite **ShelfCheck** öffnen. Unter **Dateibestand** kannst du den Dateiscan starten. Unter **Datumsabgleich** kannst du Film- und Serienbibliotheken für die Datumsänderung freigeben. Jellyfin bietet für diese beiden Funktionen optionale Zeitpläne unter **Geplante Aufgaben → ShelfCheck**. Die Standardlisten der Zeitpläne sind leer. Unter **Episodentexte** kannst du fehlende Episodentitel und Beschreibungen mit Sprach-Fallback ergänzen.

Jellyfin bezieht kompatible Plugin-Updates über dieselbe URL. Unter Docker braucht der Jellyfin-Prozess Lesezugriff auf die eingebundenen Medienpfade.

## Datumsabgleich

1. Unter **ShelfCheck → Datumsabgleich** Bibliotheken auswählen und speichern. Standardmäßig ist keine Bibliothek freigegeben. Wenn ein Pfad sowohl in einer freigegebenen als auch in einer anderen Bibliothek liegt, wird der betroffene Eintrag übersprungen.
2. **Datumsabgleich direkt starten** wählen oder optional **Gesamten Bestand als Vorschau prüfen**. Eine Vorschau ist keine Voraussetzung mehr. Sie zeigt bisheriges Hinzufügedatum, Veröffentlichungsdatum und Ausnahmen und speichert den Bericht in ShelfCheck.
3. Nach einer abgeschlossenen Vorschau heißt der Startknopf **Vorschauänderungen übernehmen**. Dieser Lauf verwendet ausschließlich deren Änderungskandidaten und offene Fehler, statt den gesamten Bestand erneut zu laden. Die Werte und Bibliotheksfreigaben werden vor dem Schreiben erneut geprüft. Neue Einträge seit der Vorschau werden beim nächsten inkrementellen Lauf erfasst.
4. Nach dem ersten abgeschlossenen Abgleich **Neue und geänderte Einträge abgleichen** verwenden. ShelfCheck fragt seit dem letzten Prüfzeitpunkt gespeicherte Einträge und offene Probleme ab. Eine paketweise Schnellprüfung vergleicht gespeicherte Datumswerte und Pfade: bereits erfolgreich bearbeitete, unveränderte Einträge einschließlich ShelfChecks eigener Schreibvorgänge gelangen nicht erneut in die Arbeitsliste. Auch reine Änderungen anderer Metadaten lösen keinen erneuten Abgleich identischer Datumswerte aus.
5. **Offene Einträge erneut prüfen** bearbeitet gezielt bisher fehlgeschlagene Einträge, Datumskonflikte, unterbrochene Einträge und Einträge ohne Veröffentlichungsdatum. Der Wiederholungsversuch verschiebt den Prüfzeitpunkt für neue Einträge nicht.

Der Abgleich verarbeitet bis zu 128 Einträge pro Paket mit höchstens zehn Schreibversuchen pro Sekunde. Die feste Wartezeit zwischen Lesepaketen ist deutlich verkürzt; die Schreibbegrenzung bleibt erhalten. Bei einem Jellyfin-Bibliotheksscan wartet er. Der Lauf übernimmt das vorhandene Veröffentlichungsdatum für Filme und Serien sowie das Erstausstrahlungsdatum der jeweiligen Episode. Fehlt das Datum, bleibt der Eintrag wie er ist. Ist derselbe Kalendertag schon eingetragen, bleibt auch die vorhandene Uhrzeit erhalten. Abgebrochene oder unterbrochene Läufe lassen sich aus dem gespeicherten Stand fortsetzen. Unter **Laufverlauf** kannst du Ergebnisse filtern und den Bericht mit den sichtbaren Details als Klartext kopieren. **Änderungen dieses Laufs rückgängig machen** stellt den alten Wert wieder her, sofern der Eintrag weiterhin freigegeben ist und noch den von ShelfCheck geschriebenen Wert hat.

Die Datumsdatenbank liegt unter `shelfcheck/dates.db`. Bei aktiviertem Jellyfin-NFO-Speicher kann Jellyfin die Datumsänderung auch in die NFO schreiben. Ein späterer Metadaten-Refresh kann das Datum aus einer vorhandenen NFO oder aus der Dateierstellungszeit übernehmen. Prüfe nach der Vorschau zunächst eine kleine Bibliothek inklusive der Anzeige **Zuletzt hinzugefügt**, deren Sortierung von der Datumsänderung betroffen sein kann.

Der Datumsbericht enthält auch für übersprungene Einträge den verfügbaren Namen, Typ, Dateipfad, passende Bibliotheken und die Jellyfin-ID. Er unterscheidet fehlende Einträge, virtuelle Einträge, fehlende Pfade, nicht lokale Pfade und Pfadausschlüsse. Bei überlappenden Bibliotheken nennt er die abgewählte Bibliothek und deren ausschließenden Pfad. Diese Angaben stehen auch unter **Bericht kopieren**.

Bei älteren Berichten mit der früheren Sammelmeldung werden die sichtbaren Einträge beim Öffnen anhand der aktuellen Jellyfin-Daten ergänzt. Die Ergänzung ist als **Aktuelle Prüfung zu einem älteren Bericht** gekennzeichnet. Ein inzwischen entfernter Eintrag lässt sich weiterhin über seine gespeicherte Jellyfin-ID zuordnen.

## Episodentitel und Beschreibungen

Unter **ShelfCheck → Episodentexte** Serien- oder gemischte Bibliotheken auswählen und die Einstellungen speichern. **Episodentexte prüfen** fragt die in Jellyfin aktivierten Episoden-Metadatenanbieter in deren Bibliotheksreihenfolge ab und **speichert passende Texte direkt während des Laufs**. Eine Vorschau oder eine zweite Übernahme ist nicht erforderlich. Für jedes Feld gilt: **Deutsch → Englisch → Originalsprache der Serie**. So kann beispielsweise der Titel auf Deutsch und die noch fehlende Beschreibung auf Englisch ergänzt werden. Leere Anbietertexte und generische Titel wie „Episode 1“ gelten nicht als Treffer.

Standardmäßig ergänzt der Abgleich nur fehlende Beschreibungen sowie leere oder generische Titel wie „Folge 3“ und Titel, die dem Videodateinamen entsprechen. Mit **Auch vorhandene Titel und Beschreibungen … ersetzen** lassen sich bestehende Texte nach derselben Sprachreihenfolge neu abrufen. Vollständig gesperrte Episoden und einzeln gesperrte Felder bleiben geschützt. Filme und Seriennamen werden nicht geändert.

Der paginierte Bericht zeigt bisherige Werte, abgerufene Texte, Anbieter, angefragte Sprache und das Ergebnis. Fortschritt und Änderungszähler erscheinen während des Laufs. Geänderte Texte, Zuordnungen und Sperren sowie aktuelle Bibliotheksfreigaben werden vor dem Schreiben erneut geprüft. Bei Konflikten bleibt die Episode unverändert. Pfade, die auch zu abgewählten Bibliotheken gehören, sind ausgeschlossen. Vorhandene Bibliotheksscans werden abgewartet.

Die Arbeitsliste enthält nur Eintrags-IDs; Episoden werden in Paketen von höchstens 128 geladen. Vollständige Episoden benötigen keine Anbieteranfrage und keine pauschale Wartezeit. Bis zu vier Arbeitsvorgänge laufen parallel, mit zusätzlichen Grenzen je Anbietertyp: bekannte TVDB-/TMDB-Episodenprovider höchstens zwei gleichzeitige Abrufe und zehn Abrufstarts pro Sekunde, andere Provider ein Abruf und fünf Starts pro Sekunde. Schreibvorgänge bleiben nacheinander auf höchstens zehn Versuche pro Sekunde begrenzt. Antworten mit Rate-Limit oder Serverfehler werden begrenzt wiederholt; erkennbare Retry-After-Angaben werden berücksichtigt. Berichtszähler werden fortgeschrieben statt bei jeder Dashboard-Abfrage über den gesamten Bericht berechnet. Die tatsächliche Laufzeit hängt von fehlenden Texten, Anbietern und deren Caches ab.

**Pausieren** speichert den Arbeitsstand; **Fortsetzen** bearbeitet die verbleibende Arbeitsliste. Das funktioniert auch nach einem Serverneustart. Ein vor dem Schreiben gespeicherter Journaleintrag ermöglicht die Nachprüfung eines unterbrochenen Schreibvorgangs. **Lauf beenden** stoppt den Lauf und gibt die Einstellungen wieder frei. Anschließend sind Fortsetzen oder ein neuer Start möglich. Ein neuer Start prüft den Bestand erneut und ersetzt den letzten Bericht samt alten Vorschlägen; bereits gespeicherte Texte bleiben erhalten. Abgebrochene Vorschauen aus älteren Plugin-Versionen werden nicht übernommen.

Fehlt die Originalsprache im Serieneintrag, versucht ShelfCheck sie über die aktiven Serienanbieter zu ermitteln. Eine Tonspurensprache wird dafür nicht geraten. Anbieter können selbst Sprach-Fallbacks verwenden; die tatsächliche Übersetzung hängt von ihren Daten und Sprachangaben ab. Fehlen Identifikation, Staffel-/Episodennummer, passende Texte oder erreichbare Anbieter, sind Treffer auch mit Fallback nicht garantiert. Der Bericht weist fehlende Texte und Anbieterfehler aus, und vorhandene Werte bleiben bei ausbleibendem Ersatz erhalten.

Einstellungen, Arbeitsliste und letzter Ergebnisbericht liegen unter `shelfcheck/episodes.db` und bleiben bei einem Neustart erhalten. Bei aktivierten NFO-Speichern kann Jellyfin die Änderungen auch dort ablegen; ein späterer regulärer Metadaten-Refresh kann die Texte erneut ändern. Der Abgleich startet manuell im Plugin oder über **Geplante Aufgaben → ShelfCheck → Episodentexte prüfen**. Ein pausierter Lauf wird über diese Aufgabe fortgesetzt. Es gibt keinen voreingestellten Zeitplan. Globale Spracheinstellungen werden nicht geändert.

## Staffel-IDs prüfen und gezielt reparieren

Unter **ShelfCheck → Staffel-IDs prüfen** Serien- oder gemischte Bibliotheken ausdrücklich auswählen, speichern und **Prüfung starten** wählen. Ohne Bibliotheksauswahl wird nichts verarbeitet. Die Funktion prüft ausschließlich vorhandene Staffeln; sie ändert keine Jellyfin-Kennungen, NFO-Dateien, Medien, Datumswerte, Bilder oder Benutzerzustände und startet keinen Metadaten-Refresh oder Datumsabgleich. Das separate Plugin „Serien-Updates“ wird nicht aufgerufen oder verändert.

Zuerst liest ShelfCheck Staffel-/Serienkennungen und vorhandene `season.nfo`-Dateien in Paketen von höchstens 100 Staffeln mit bis zu fünf parallelen Einlesevorgängen. Bestandsaufnahmen und Prüfergebnisse werden gebündelt gespeichert; Bibliotheksumfang und Fortschritt werden nicht mehr bei jeder einzelnen Staffel vollständig neu eingelesen beziehungsweise geschrieben. Ein zusätzlicher Datenbankindex beschleunigt die Prüfung mehrfach verwendeter Kennungen. Berücksichtigt werden `tvdbid`, `tmdbid` und entsprechende `uniqueid`-Tags einschließlich ID-Aliassen und mehrfach vorhandener Tags. Gleichheit mit der Serienkennung, Wiederverwendung einer Kennung bei verschiedenen Staffelnummern sowie widersprüchliche Jellyfin-/NFO-Werte ergeben zunächst einen **lokalen Verdacht**. Gleiche Zahlen allein sind kein Fehlernachweis. Leere/ungültige XML-Dateien, mehrdeutige ID-Tags, verknüpfte oder unlesbare Pfade werden mit einem Hinweis ausgewiesen. NFOs über 4 MiB werden nicht eingelesen.

Standardmäßig werden nur Verdachtsfälle extern geprüft. **Auch lokal unauffällige Staffelkennungen … prüfen** erweitert dies auf den gesamten ausgewählten Staffelbestand und erzeugt entsprechend mehr Anbieteranfragen. Ohne externe Prüfung bleibt ein Eintrag ausdrücklich **Nicht extern geprüft**. Fehlende Kennungen bleiben **Kennung fehlt**; sie werden nicht als nachgewiesene Fehlkennung zur Reparatur deklariert.

Die Leseadapter verwenden ausschließlich die bereits vorhandenen, in der Bibliothek aktiven Staffelprovider und deren registrierte Clients. Unterstützt sind zunächst **TVDB 24.0.0.0** und der **TMDB-Provider aus Jellyfin 12.4.0.0**. Sie führen keine eigene Anmeldung mit kopierten Zugangsdaten durch. Fehlt ein Provider oder Client oder weicht dessen Assembly-Version ab, steht dies im Bericht; ShelfCheck rät keine Zuordnung. Der im Dashboard und im Lauf gespeicherte Versionsstand stammt aus dem Server, auf dem der Benutzer die Prüfung startet.

TVDB muss in seiner Serienliste genau eine Staffel mit passender Nummer und Reihenfolge liefern. Deren Detailantwort muss ID, Serien-ID, Nummer und Staffeltyp bestätigen. Ein leerer Jellyfin-Reihenfolgewert entspricht beim TVDB-Provider `official`; andere Werte werden ausdrücklich geprüft und nicht stillschweigend darauf zurückgesetzt. Specials mit Nummer 0 sind gültig. TMDB wird anhand seiner Serien-Staffelliste und des serienbezogenen Staffelabrufs geprüft; widersprüchliche externe TVDB-Serienreferenzen werden gemeldet. Alternative Reihenfolgen oder Episodengruppen werden bei TMDB vorerst als **unklar** übersprungen. Abschließend muss ein bereinigter Abruf über den aktiven Metadatenprovider dieselbe Staffel-ID ergeben. Hierfür werden ausschließlich neue Suchdaten verwendet; die gespeicherten IDs bleiben unangetastet.

**Bestätigte Abweichung** bedeutet, dass ein vorhandener Wert nicht zur ermittelten Staffel der gespeicherten Serie passt. Die Serienidentifikation selbst basiert auf den vorhandenen Serienkennungen. Ein `404` allein ist kein Fehlernachweis. Bleibt ein Anbieter unerreichbar oder eine Zuordnung mehrdeutig, erscheint kein bestätigter Reparaturvorschlag. Bis zu fünf Serien-Jobs prüfen unabhängig voneinander; innerhalb einer Serie bleiben die Staffeln geordnet. Je Anbieter sind höchstens zwei gleichzeitige Abrufe mit mindestens 100 ms Abstand zwischen Abrufstarts möglich. Vorübergehende Fehler werden höchstens dreimal versucht; ein gemeldetes `Retry-After` gilt gemeinsam für diesen Anbieter. Wartezeiten eines Anbieters beeinflussen den anderen nicht. Der begrenzte ShelfCheck-Cache teilt auch gleichzeitig laufende Serienabrufe zwischen den Jobs. Dashboard und Reparaturbericht zeigen die Anzahl aktiver Jobs.

**Pause** speichert die Arbeitsliste zum Fortsetzen, auch nach einem Serverneustart. **Prüfung beenden** stoppt den Lauf endgültig; die bisherigen Ergebnisse bleiben erhalten. Laufende Bibliotheksscans werden abgewartet. Ändern sich Bibliotheksumfang oder Anbieterversionen, ist eine neue Prüfung erforderlich. Änderungen an Eintrag oder NFO während der Prüfung werden als **Zwischenzeitlich geändert** gemeldet.

Einstellungen, Arbeitslisten, NFO-Prüfsummen und Berichte liegen getrennt vom Datumsabgleich unter `shelfcheck/season-ids.db`. Die letzten 20 Läufe sind im Dashboard auswählbar; ihre gespeicherten Ergebnisse bleiben bestehen. Anbieter, Ergebnis und Serie/Pfad lassen sich filtern. **Sichtbare Ergebnisse kopieren** kopiert die aktuelle Ergebnisseite einschließlich bisheriger Werte, ermittelter ID, Serienreferenz und Prüfnachweis.

### Reparatur nach ausdrücklicher Auswahl

Nach einer vollständigen Prüfung die bestätigten Staffeln über die Kontrollkästchen auswählen oder **Alle bestätigten Staffeln dieses Prüflaufs passend zur Serien-/Pfadsuche** verwenden. Bei einer gewählten Staffel werden alle bestätigten TVDB-/TMDB-Abweichungen zusammen behandelt, auch wenn gerade nur ein Anbieter angezeigt wird. **Ausgewählte Staffeln reparieren** beziehungsweise **Bestätigte Treffer reparieren** startet die Reparatur direkt im Hintergrund. Eine zusätzliche Reparaturvorschau ist nicht erforderlich. Der Start legt nur eine dauerhafte Arbeitsliste an; aktuelle Staffel-/NFO-Werte werden unmittelbar vor der jeweiligen Reparatur geprüft. Dadurch muss der Browser nicht erst tausende vollständig vorbereitete Vorschläge laden. Pro Lauf sind höchstens 5.000 Staffeln möglich; größere Auswahlen nach Serie oder Pfad eingrenzen. Eine Prüfung allein erteilt weiterhin keine Schreibfreigabe: Erst der ausdrücklich gewählte Reparaturknopf startet Änderungen. Bereits abgeschlossene kompatible Prüfberichte können auch nach einem ShelfCheck-Update verwendet werden.

Der Lauf arbeitet mit **bis zu fünf parallelen Serien-Jobs und darin nur den betroffenen Staffeln**. Innerhalb jeder Serie werden die Staffeln nacheinander bearbeitet. Anbieterabrufe und Dateiarbeit verschiedener Serien können sich überlappen; die kurzen Jellyfin-Datenbanktransaktionen werden koordiniert nacheinander ausgeführt. Die frühere pauschale Pause nach jeder Staffel entfällt. Episoden werden weder einzeln abgefragt noch aktualisiert. Es erfolgt kein rekursiver Serien-Refresh. Vor jedem Schreibschritt werden Bibliotheksfreigabe, Serienzuordnung, Metadatensperren, Kennungen, NFO-Prüfsumme und geschützte Staffelwerte erneut verglichen. Gemeinsam von mehreren Staffeln verwendete NFO-Pfade und geänderte Einträge werden nicht automatisch repariert. Eine bibliotheksübergreifende Zusammenführung verschiedener Serien-Einträge findet nicht statt.

Der Ablauf pro Staffel:

1. Original-NFO und bisherige Kennungen dauerhaft im Jellyfin-Datenverzeichnis unter `shelfcheck/season-repairs/<Lauf-ID>/` sichern; den Schreibschritt im separaten `journal.db` protokollieren.
2. Die gesicherte NFO aus dem Staffelordner entfernen und ausschließlich die bestätigten falschen Staffel-Providerkennungen zurücksetzen. Serien- und Episodenkennungen bleiben erhalten.
3. Die ausgewählten Kennungen über die aktiven Jellyfin-Staffelprovider mit bereinigten Suchdaten neu abrufen. Der Abruf muss die Vorschau weiterhin bestätigen. Anbieter-Caches können verwendet werden; dies ist keine vollständige Metadatenersetzung.
4. Eine neue NFO mit den bestätigten Kennungen erstellen. Bei einer vorhandenen NFO bleiben die übrigen XML-Inhalte einschließlich Datums-, Bild- und Benutzerinformationen erhalten; sämtliche relevanten ID-Tags werden konsistent korrigiert. War keine NFO vorhanden, wird sie aus den vorhandenen Staffelwerten mit den neuen Kennungen erzeugt. Diese ausdrücklich gestartete Aktion schreibt die NFO selbst, ohne globale NFO-Einstellungen zu ändern.
5. Ausschließlich die ausgewählten Staffel-Providerzuordnungen in Jellyfins Datenmodell speichern und Kennungen sowie NFO-Inhalt nachprüfen. Der Schreibadapter unterstützt Jellyfin **12.4.0.0**; er schreibt keine anderen Metadaten, Bilder oder Benutzerzustände und ruft keinen Datumsabgleich auf.

Scheitert ein Abruf oder Schreibschritt, versucht ShelfCheck die eigenen Teiländerungen sofort zurückzunehmen. Enthalten Datei oder Eintrag inzwischen fremde Änderungen, werden sie nicht überschrieben; der Bericht meldet **Rücknahme erforderlich**, und die Sicherung bleibt erhalten. Der Lauf stoppt in diesem Fall zur Klärung. Dateisystem und Datenbank bilden keine gemeinsame atomare Transaktion; das dauerhafte Journal dokumentiert deshalb auch Zwischenschritte. Nach einem Serverneustart werden offene Schreibschritte niemals als erfolgreich behandelt.

### Rücknahme und Fortsetzung

Unter **Reparaturen und Rücknahme** den betreffenden Lauf auswählen und **Rücknahme eigener Änderungen vorbereiten** wählen. Die Vorschau zeigt die betroffenen Staffeln. Erst die gesonderte Bestätigung stellt die früheren Staffelkennungen und die gesicherte Original-NFO bytegenau wieder her. Eine ursprünglich fehlende NFO wird wieder entfernt. Eigene unvollständige Reset-Schritte können über denselben Weg wiederhergestellt werden. Fremde Änderungen an NFO, Kennungen oder Staffelmetadaten verhindern die automatische Rücknahme. Sicherungen werden nicht automatisch gelöscht.

**Reparatur pausieren** bricht laufende Anbieterabrufe mit Wiederherstellung aller gerade bearbeiteten Staffeln ab; bereits abgeschlossene Staffeln bleiben erhalten. **Reparatur fortsetzen** bearbeitet anschließend nur offene Staffeln aus der gespeicherten Arbeitsliste, auch solche, die vor dem Pausieren noch nicht vorbereitet wurden. Das funktioniert auch nach einem Serverneustart. **Wartet auf Vorbereitung** zählt diese noch nicht einzeln geprüften Ziele; die paginierte Ergebnisliste zeigt die bereits vorbereiteten oder bearbeiteten Staffeln. Ein unterbrochener Schreibschritt mit Status **Rücknahme erforderlich** muss zuerst wiederhergestellt werden. Die lesende Prüfung und die Reparatur laufen nicht gleichzeitig. Andere bestehende ShelfCheck-Funktionen und das separate Plugin „Serien-Updates“ werden durch die Reparatur nicht aufgerufen.

## Startseiten-Reihenfolge

Unter **ShelfCheck → Startseiten-Reihenfolge** eine Film-, Serien- oder gemischte Bibliothek wählen, Titel hinzufügen und per Ziehen oder mit den Pfeilen sortieren. In gemischten Bibliotheken kannst du Filme und Serien in derselben Liste anordnen. Anschließend **Feste Reihenfolge für diese Bibliothek aktivieren** auswählen, speichern und die Jellyfin-Startseite neu laden. Jede Bibliothek hat ihre eigene Liste.

In **Kürzlich hinzugefügt** erscheinen die festgelegten Titel zuerst. Ihre Reihenfolge bleibt bei neuen Filmen und Folgen erhalten. Weitere Titel folgen in Jellyfins normaler Reihenfolge. Bibliotheksrechte, Jugendschutz und das Ausblenden gesehener Inhalte gelten weiterhin. Die sichtbare Anzahl richtet sich nach dem jeweiligen Client.

Die Reihenfolge wird separat im Jellyfin-Datenverzeichnis unter `shelfcheck/home-order.json` gespeichert. Datumsabgleich und Dateibestand bleiben für dieselbe Bibliothek nutzbar. Über das Kontrollkästchen kannst du zur normalen Reihenfolge zurückschalten und die gespeicherte Liste später wieder aktivieren. Getestet mit der Jellyfin-Webstartseite in Version 12.4.

## Bericht lesen

| Befund | Bedeutung |
| --- | --- |
| Ohne Video | Im Titel- oder Staffelordner und seinen vollständig geprüften Unterordnern wurde keine von Jellyfin erkannte Videodatei gefunden. |
| Nur Trailer und Extras | Im vollständig geprüften Ordner liegen Videodateien, die Jellyfins Namensregeln als Trailer oder Extras erkennen. |
| NFO fehlt | Bei einer Videodatei fehlt die passende NFO oder bei einer Serie mit Videos die `tvshow.nfo`. Die Prüfung betrifft ausschließlich das Vorhandensein, nicht den Inhalt. |
| Poster fehlt | Ein passendes lokales Bild fehlt. Zentral in Jellyfin gespeicherte Bilder liegen außerhalb dieser Prüfung. |
| Platzhaltercover | Ein ShelfCheck-Platzhalter wurde lokal erkannt oder bei der letzten ShelfCheck-Bildaktion erfasst. Eine erneute Bildaktion sucht wieder nach einem echten Poster. |
| Staffelordner fehlt | Die Serie enthält keinen erkannten Staffelordner. Eine flache Episodenablage kann beabsichtigt sein. |
| Ungeprüft | Ein Bereich war nicht erreichbar, verknüpft, mit `.ignore` markiert oder zu tief verschachtelt. Der betroffene Titel erhält bei unklarem Inhalt keinen Befund „Ohne Video“. |
| Ablage prüfen | Im Stamm einer Serienbibliothek wurden lose Videodateien gefunden. |

Die Übersicht zeigt laufend Titel, gelesene Ordner, Videos und Befunde sowie aktuellen Pfad, Laufzeit und letzte Aktivität. Anklickbare Befundzahlen filtern die Ergebnisse direkt; ihre Zähler berücksichtigen die Bibliotheksauswahl und Pfadsuche. Ein Pfad kann mehrere Befunde haben. Bibliothek, Befundtyp und Pfadsuche lassen sich kombinieren. Pro Seite werden bis zu 50 Treffer angezeigt. Die Bibliotheksauswahl ist einklappbar und zeigt die Anzahl ausgewählter Bibliotheken.

Unter **Dateibestand → Bibliotheken für diesen Scan** kannst du Bibliotheken ausschließen und die Auswahl speichern. Auch enthaltene Unterpfade ausgeschlossener Bibliotheken werden übersprungen. Die Auswahl gilt für den nächsten manuellen oder geplanten Dateiscan und ist unabhängig von der Freigabe für Datumsänderungen.

**Pause** hält den Dateiscan an der aktuellen Stelle im laufenden Server an. **Fortsetzen** arbeitet dort weiter. **Abbrechen** beendet den Scan und speichert die bis dahin erfassten Ergebnisse als Teilbericht. Etwa alle 30 Sekunden wird zusätzlich ein Zwischenstand gespeichert. Nach einem Serverneustart erscheint ein unterbrochener Dateiscan als Teilbericht und kann neu gestartet werden. Ein Dateisystemzugriff, der gerade auf das Netzlaufwerk wartet, muss zurückkehren, bevor Pause oder Abbruch greifen können.

Der Datumsabgleich zeigt zusätzlich Kandidaten, bearbeitete Einträge, Änderungen, Hinweise und Fehler sowie aktuellen Titel, Laufzeit und letzte Aktivität. Die Schnellprüfung nennt die Zahl bereits geprüfter und unverändert ausgelassener Einträge. Einzelne gespeicherte Datumsänderungen erscheinen laufend im Bericht. **Abbrechen** beendet einen aktiven Abgleich mit erhaltenem Änderungsprotokoll. **Pause** speichert den Fortschritt zum späteren Fortsetzen.

## Bulk-Aktionen für Befunde

Über die Kontrollkästchen im Bericht kannst du einzelne Treffer oder die sichtbare Seite auswählen. **Alle passenden Treffer des aktuellen Filters** bezieht weitere Ergebnisseiten ein. Die Vorschau zeigt vor dem Start alle betroffenen Pfade.

- **Defekte Verknüpfungen löschen** bearbeitet ausschließlich Befunde „Ziel der Dateiverknüpfung nicht erreichbar“. Vor jedem Löschen prüft ShelfCheck erneut den Bibliothekspfad, die Dateiverknüpfung und ihr Ziel. Erreichbare Ziele, normale Dateien und Verzeichnisverknüpfungen werden übersprungen. Die Dateiverknüpfung wird endgültig entfernt. Ein zugeordneter Jellyfin-Videoeintrag wird über dessen Bibliotheksverwaltung abgeglichen. Scheitert dieser zweite Schritt, nennt der Bericht den erforderlichen Bibliotheksscan.
- **Ordner ohne Video löschen** bearbeitet Befunde „Ohne Video“ bei Filmen, Serien, Staffeln und noch nicht zugeordneten Titeln. Die Einordnung als „Titel“ verhindert die Auswahl und Löschung nicht mehr. Vor jedem Entfernen prüft ShelfCheck erneut den gesamten Ordner einschließlich aller Unterordner. Videos, Medienplatzhalter, weitere Verknüpfungen, .ignore oder nicht vollständig lesbare Bereiche verhindern die Löschung. Die bestätigte Löschung entfernt den gewählten Ordner, seine videolosen Unterordner und Begleitdateien wie NFOs, Poster und Untertitel. Bibliotheksstämme sowie Ordner, in denen weitere Bibliotheken eingebunden sind, bleiben geschützt. Bei einer einzeln gewählten Staffel bleibt der übergeordnete Serienordner erhalten.
- **Fehlende Bilder holen** bearbeitet Treffer „Poster fehlt“ und „Platzhaltercover“. ShelfCheck ruft für den zugehörigen Jellyfin-Titel die Bildaktualisierung mit den aktivierten Anbietern, deren Reihenfolge und den Bildlimits der Bibliothek auf. Bereits vorhandene echte Bilder werden beibehalten. Ein erfolgreicher Abruf kann die Bilder im Jellyfin-Metadatenverzeichnis speichern. Ob sie direkt im Medienordner landen, bestimmt die Bibliothekskonfiguration. Deshalb kann der Dateiscan weiterhin ein fehlendes lokales Poster melden, obwohl Jellyfin bereits ein echtes Poster anzeigt.

Wenn danach weiterhin kein echtes Poster vorhanden ist, prüft ShelfCheck die aktiven Posteranbieter in ihrer konfigurierten Reihenfolge ausdrücklich auf ein passendes Bild. Erst nach abgeschlossener, fehlerfreier Suche ohne Treffer erhalten **Filme und Serien** das generische Cover. **Staffeln** erhalten ausschließlich das separate Bild **„Kein Staffelposter vorhanden.“**. Episoden erhalten keinen solchen Platzhalter. Bei Anbieter- oder Netzwerkfehlern wird ein Fehler gemeldet und kein Platzhalter neu eingesetzt. Sind Poster deaktiviert oder ist keine geeignete Bildquelle aktiv, bleibt der Eintrag mit einem Hinweis unverändert.

Die Bulk-Anzeige zählt **Platzhalter** getrennt von erfolgreich geholten echten Bildern. Über den Filter **Platzhaltercover** kannst du später erneut nach echten Postern suchen. ShelfCheck erkennt seine Platzhalter am Bildinhalt und ersetzt sie, sobald ein echtes Poster verfügbar ist. Der zusätzliche Index unter `shelfcheck/posters.db` macht auch zentral gespeicherte Platzhalter im Bericht filterbar und bleibt nach einem Serverneustart erhalten. Das passiert ausschließlich innerhalb der gestarteten Bildaktion.

Die Option **Beim Löschen defekter Verknüpfungen anschließend videolose Filmordner samt Begleitdateien entfernen** ist standardmäßig aktiviert. Die Vorschau listet die Verknüpfungen und die anschließend zu prüfenden Filmordner auf. Nach dem Entfernen eines Links wird dessen Filmordner erneut geprüft und nur bei vollständig geprüftem, videolosem Inhalt bereinigt. Solange weitere Videos oder Verknüpfungen darin liegen, bleibt der Filmordner erhalten. Für videolose Staffeln, Serien und andere Titel startest du die bestätigte Aktion **Ordner ohne Video löschen**.

Bulk-Aktionen arbeiten nacheinander und warten auf einen laufenden Jellyfin-Bibliotheksscan. **Bulk-Aktion abbrechen** beendet weitere Arbeit. Fertige Aktionen bleiben erhalten. Fortschritt und die letzten 50 Einzelergebnisse erscheinen im Dashboard. Das vollständige Einzelergebnisprotokoll liegt unter `shelfcheck/actions/<Lauf-ID>.jsonl`. Nach einem Serverneustart wird ein offener Lauf als unterbrochen angezeigt.

Die Bibliotheksauswahl ist nach Jellyfin-Typ gruppiert. Jede Gruppe bietet **Alle auswählen** und **Alle abwählen**. Der Dateiscan unterstützt zusätzlich Musikvideo- und Heimvideobibliotheken. Musik, Bücher und Sammlungen werden mit ihrem Typ angezeigt und sind für den Video-Dateiscan deaktiviert. Der Datumsabgleich umfasst Filme, Serien und gemischte Bibliotheken.

### Welche Ablage wird erkannt?

- Jeder unmittelbare Unterordner eines Bibliothekspfads gilt als Titel. Zusätzliche Gruppierungsebenen wie `Filme/A–Z/A/Filmtitel` benötigen passend konfigurierte Bibliothekspfade. Lose Filme im Bibliotheksstamm werden einzeln geprüft.
- Videodateien werden rekursiv anhand der Endungen des laufenden Jellyfin-Servers erkannt, einschließlich `.strm` und Disc-Dateien wie `.iso` und `.m2ts`. Extras zählen zur Anzahl der Videodateien. Eigene Namensregeln von ShelfCheck sind dafür nicht nötig, da es die Kriterien des Servers verwendet. Geprüft wird die Existenz, die Abspielbarkeit bleibt offen.
- Als Titelposter zählen unter anderem `cover.jpg`, `poster.jpg`, `folder.jpg`, `default.jpg`, bei Filmen auch `movie.jpg` und bei Serien `show.jpg`. Unterstützt werden JPG, JPEG, PNG, WebP und TBN. Bei Filmen zählt auch `Filmtitel-poster.jpg` oder `Filmtitel.jpg` passend zum Videodateinamen. Bei einzelnen Dateien direkt im Stamm ist ein dateibezogenes Poster erforderlich.
- Bei Filmen zählt `movie.nfo` oder eine NFO mit dem Basisnamen der Videodatei; eine `movie.nfo` im Filmordner gilt auch für dort untergeordnet abgelegte Filmversionen. Bei Serien wird `tvshow.nfo` und je Episode eine NFO mit demselben Basisnamen gesucht. Die Prüfung erfolgt beim vorhandenen Verzeichnislesen und öffnet keine NFO-Inhalte. Auch leere NFO-Dateien zählen als vorhanden. Trailer und Extras sowie Musikvideo- und Heimvideobibliotheken erhalten keine NFO-Befunde. Eine fehlende NFO ist ein Hinweis, kein Nachweis für einen Jellyfin-Einlesefehler.
- Staffelordner werden z. B. als `Season 01`, `Staffel 1`, `Series 1`, `S01` und `Specials` erkannt. Das Staffelposter darf auch im Serienordner als `season01-poster.jpg` bzw. `season-specials-poster.jpg` liegen. In gemischten Bibliotheken dienen erkennbare Staffelordner zur Zuordnung als Serie.
- Verzeichnisverknüpfungen werden als ungeprüft gemeldet. Erreichbare Dateiverknüpfungen zählen. Für die Medienablage genügen schreibgeschützte Mounts.

## Entwicklung und Releases

```sh
dotnet build ShelfCheck/ShelfCheck.csproj -c Release
dotnet run --project checks/ScannerChecks.csproj -c Release
```

Ein Tag im Format `v1.2.3.0` startet den GitHub-Workflow. Nach erfolgreichem Build und Scannertests veröffentlicht er das installierbare ZIP und ergänzt den Katalog mit Ziel-ABI und MD5-Prüfsumme. Der Plugin-Bezeichner bleibt über Releases hinweg stabil.
