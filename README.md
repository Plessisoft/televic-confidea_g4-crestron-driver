# Televic Confidea G4 Crestron driver

Bibliothèque SIMPL# pour piloter un **Televic Confidea WAP G4** (avec ou sans Dante) depuis un processeur Crestron série 4, par l'API Confero.

*SIMPL# library to control a Televic Confidea WAP G4 (with or without Dante) from Crestron 4-Series processors, using the Confero API. Tested versions and timings: [COMPATIBILITY.md](COMPATIBILITY.md).*

> **État : à valider.** Essayée sur un système simulé uniquement. Le programme d'exemple n'a pas été compilé avec le SDK Crestron.

Projet indépendant, sans lien avec Televic ni Crestron. Des modules Crestron pour Confero existent aussi sur le [Crestron Application Market](https://applicationmarket.crestron.com/).

## Utilisation

```csharp
var api = new ConferoApi("192.168.1.70", "jeton-api");
var conference = new ConferoSystem(api);
conference.SeatChanged += seat => { /* micro ou demande de parole */ };
conference.StateChanged += () => { /* autres retours */ };
conference.Start();

conference.SetMicrophone(3, true);
conference.MuteAll();
```

| Fonction | Méthode |
|---|---|
| Micros | `SetMicrophone`, `ToggleMicrophone`, `MuteAll`, `MuteDelegates` |
| Rôle d'une place : délégué, VIP, président, auditeur | `SetRole` |
| Batterie par poste | `Units`, événement `BatteryLow` |
| Demandes de parole | `ClearRequests` |
| Mode micro et nombre de micros ouverts | `SetDiscussion` |
| Volume des haut-parleurs, en dB | `SetVolume` |
| Enregistrement | `SetRecording` |
| Réunion | `StartMeeting`, `StopMeeting` |
| Système | `TurnOffUnits`, `Reboot` |

- **Notifications :** Confero signale chaque changement, sans interrogation périodique. Après une coupure, tout l'état est relu.
- **Volume :** `SetVolume` s'arrête à `MaxVolumeDb`, réglé à 0 dB.
- **Hors ligne :** un ordre est abandonné, pas rejoué plus tard.
- **Batteries :** `Units` donne pour chaque poste la place, la charge de ses deux batteries et l'autonomie. `BatteryLow` prévient sous `LowBatteryThreshold`, 20 % par défaut. Certains firmwares renvoient toujours 0 : la charge vaut alors -1, inconnue.

## Dante

L'API du G4 ne pilote pas le Dante. Les 8 entrées et 8 sorties se configurent dans Confero, et leurs liaisons dans Dante Controller. Le volume de l'API est celui des haut-parleurs des postes ; le niveau des canaux Dante se règle dans le DSP.

## Préparer le WAP

1. Dans Confero, onglet des réglages de l'API, choisir l'API sécurisée et générer un jeton.
2. Sans certificat, l'API est en HTTP sur le port 9080 : le jeton circule en clair, garder le WAP sur un réseau isolé.
3. Avec un certificat installé, elle passe en HTTPS sur le port 9443 : `new ConferoApi(ip, jeton, true)`. Pour un certificat auto-signé, donner son empreinte SHA-1 en quatrième paramètre.

Ne jamais publier le jeton.

## Tester

```
python tools/confero_test.py --ip 192.168.1.70 --model "Confidea WAP G4 Dante" --year 2021 --seat 1
python tools/build_table.py
```

- `--seat 1` ouvre brièvement le micro de la place 1.
- `--role 3` change le rôle de la place 3, puis le rétablit.
- `--recording` démarre puis arrête un enregistrement.
- `--reboot` redémarre le WAP et mesure la durée.

Le jeton est demandé, jamais enregistré. Les réglages sont rétablis. Le premier script écrit dans `results/`, le second met à jour [COMPATIBILITY.md](COMPATIBILITY.md).

## Tests du projet

```
python -m unittest discover tests
```

## Références

- [API Confero 7.21 pour G4](https://tcs-static.azurewebsites.net/confero-customer-api/7.21_G4/index.html)
- [Documentation Televic](https://conference.televic.digital/knowledgebase/products/confero/)

## Contact

[Ouvrir une issue](https://github.com/Plessisoft/televic-confidea_g4-crestron-driver/issues), avec la version de Confero, sans jeton ni adresse publique.

## Licence

[MIT](LICENSE)
