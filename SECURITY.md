# Sicherheit

## Eine Lücke melden

Bitte **nicht als öffentliches Issue.** Nutzen Sie bei GitHub die private
Meldung: *Security → Report a vulnerability*. Die Funktion ist für dieses
Repository eingeschaltet; was Sie dort schreiben, sieht nur ich.

Dies ist ein Werkzeug für den eigenen Rechner, kein Produkt mit
Bereitschaftsdienst. Eine Antwort kann ein paar Tage dauern. Ein Dankeschön
gibt es trotzdem.

## Welche Stände gepflegt werden

Nur `main` und das jeweils neueste Release. Ältere Releases werden nicht
nachgepflegt; die Auto-Aktualisierung bringt installierte Kopien von selbst auf
den neuesten Stand.

## Angriffsfläche

Von allen meinen öffentlichen Repositories hat dieses die größte
Angriffsfläche, und sie liegt vollständig auf dem Rechner des Benutzers. Drei
Dinge sind hervorzuheben:

- **Es hört mit.** Das Werkzeug greift auf das Mikrofon zu. Aufnahmen und
  Zwischenstände sind Sprachaufzeichnungen — mit allem, was gerade im Raum
  gesagt wird.
- **Es tippt.** Erkannter Text wird in das Fenster geschrieben, das gerade den
  Fokus hat. Das ist der Zweck, aber es ist auch eine Fähigkeit, die man
  normalerweise keinem Programm leichtfertig gibt: wer den erkannten Text
  beeinflussen kann, tippt in ein fremdes Fenster.
- **Es lädt Modelle.** Einmalig werden Sprachmodelle heruntergeladen. Sonst
  verlässt kein Ton den Rechner — das ist die zentrale Zusage dieses Projekts.
  Ein Weg, über den doch Audio abfließt, ist die schwerwiegendste Lücke, die
  dieses Werkzeug haben kann. Bitte melden.

Dazu kommt die Lieferkette: ein gebündelter Python-Teil, eine
selbstenthaltende .NET-Datei und eine Auto-Aktualisierung. Wer die
Aktualisierung unterschieben kann, hat den Rechner.

## Was dafür getan ist

| Maßnahme | Wo |
|---|---|
| Geheimnis-Suche und Schwachstellen-Prüfung bei jedem Lauf | `.github/workflows/security.yml` |
| Releases entstehen nur aus einem Tag, über einen nachvollziehbaren Lauf | `.github/workflows/release.yml` |
| Fremde Actions auf Commit-Hash festgenagelt | `.github/workflows/` |
| Zentrale Paketverwaltung und festgelegte Paketquellen | `Directory.Packages.props`, `nuget.config` |
| Was aus einer echten Installation bestätigt ist, steht aufgeschrieben | `docs/MANUAL_VERIFICATION.md` |
| Dependabot und Renovate, Sicherheitswarnungen, private Meldung | `.github/dependabot.yml`, `renovate.json` |
