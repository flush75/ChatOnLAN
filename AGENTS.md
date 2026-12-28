# Consignes
- C# .NET 8, Avalonia, SQLite. Séparer UI, réseau, stockage et paramètres.
- TEXTES.md est la source unique des libellés ; ABOUT.md alimente la fenêtre À propos.
- Préserver les identifiants immuables des messages et leur contenu exact.
- Tester découverte, reconnexion, synchronisation et déduplication avant livraison.
- Ne pas introduire de serveur central. Garder le protocole versionné.

## Branche Android V0.2
- Développer exclusivement sur android/v0.2. Conserver intégralement les sources Windows dans src et la branche main.
- L'application Android compile les mêmes fichiers Network.cs, Storage.cs et Settings.cs. Conserver le protocole 1 sur UDP 45731 et TCP, ainsi que les identifiants SQLite.
- Android 8 (API 26) minimum. Le service au premier plan est propriétaire du moteur réseau, indépendamment de l'activité.
- Les libellés Android sont ajoutés à TEXTES.md ; les permissions restent déclarées dans le manifeste.
- Exécuter valider.bat après les modifications. La génération de l'APK via compiler.bat est manuelle.
