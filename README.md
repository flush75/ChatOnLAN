# ChatOnLAN V0.1

Messagerie commune P2P sur le réseau local, pour Windows 10 et 11 x64.

## Utilisation

Lancer dist/win-x64/ChatOnLAN.exe. Aucun runtime .NET ni installation nécessaire. Choisir le pseudo et les notifications, puis ouvrir le chat. Autoriser ChatOnLAN sur le réseau privé si le pare-feu Windows le demande. Les ordinateurs doivent pouvoir communiquer entre eux sur le LAN (UDP 45731 et TCP sur un port dynamique). Fermer la fenêtre masque l'application dans la zone de notification ; Quitter l'arrête.

Les données sont conservées dans %LOCALAPPDATA%/ChatOnLAN. Chaque participant conserve une copie SQLite locale. La découverte se répète toutes les trois secondes et les pairs échangent leurs inventaires d'identifiants et les messages manquants. Les messages sont persistés avant leur transmission.

## Compiler et tester

dotnet build src/ChatOnLAN.csproj

dotnet run --project tests/Integration.csproj

dotnet publish src/ChatOnLAN.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -o dist/win-x64

Le test d'intégration utilise deux instances réseau et deux bases indépendantes sur une même machine. Une validation complémentaire entre deux PC Windows 10/11 est nécessaire pour vérifier les pare-feu et la configuration du LAN réel.

## Architecture

- Program.cs : interface Avalonia et intégration de la zone de notification.
- Network.cs : découverte IPv4, connexions TCP et protocole versionné.
- Storage.cs : modèles et stockage SQLite.
- Settings.cs : paramètres et démarrage Windows.

Le protocole actuel transporte les messages en clair. Les évolutions prévues pourront étendre le modèle de message, le protocole et les services indépendamment de l'interface.

## Android V0.2 (branche android/v0.2)

Le projet Android se trouve dans android/ et compile directement les sources communes Windows (Network.cs, Storage.cs, Settings.cs). Le projet src/ reste identique à V0.1. La branche main garde la version Windows.

Prérequis de compilation : SDK .NET 10, charge de travail android, JDK 17 et SDK Android API 36 avec les outils de compilation correspondants. ANDROID_HOME et JAVA_HOME doivent pointer vers les installations locales.

- Installation de la charge de travail : dotnet workload install android. Les scripts utilisent aussi un SDK .NET local dans .dotnet-android/ avec la charge de travail Android installée.
- Validation : valider.bat (tests Windows, tests d'interopérabilité entre assemblies .NET 8 et .NET 10, compilation Android et génération du manifeste sans création de l'APK).
- Production manuelle : compiler.bat. L'APK multiarchitecture signé pour une installation locale est copié à la racine sous le nom ChatOnLAN-V0.2.apk.

Le portage cible Android 8 (API 26) et supérieur, avec target SDK 36. Les paramètres et la base SQLite sont stockés dans l'espace privé de l'application. Le service réseau au premier plan reçoit les messages lorsque l'activité est masquée, avec une notification système permanente. Le démarrage au boot Android est facultatif et désactivé par défaut. Android peut suspendre le réseau en veille profonde ou arrêter les services selon les réglages de batterie du constructeur ; la synchronisation rattrape ensuite les messages manquants.

Les notifications sonores et visuelles sont réglables séparément. Autoriser les notifications système sur Android 13 et supérieur pour les alertes visuelles. Sur un clavier physique, Entrée envoie, Maj+Entrée insère un saut de ligne. Sur le clavier tactile, utiliser Envoyer et la touche retour à la ligne.

### Validation sur appareils

Après génération et installation manuelles, connecter un PC Windows V0.1 et un appareil Android au même LAN Wi-Fi (sans isolation entre clients).
1. Ouvrir ChatOnLAN sur les deux appareils et vérifier la présence mutuelle.
2. Envoyer un message depuis chaque appareil, avec accents, sauts de ligne et tabulations ; vérifier l'adresse IP et la copie intégrale.
3. Mettre Android en arrière-plan, envoyer depuis Windows, vérifier la notification et le compteur.
4. Désactiver le son puis les alertes visuelles séparément et répéter.
5. Couper le Wi-Fi Android, envoyer des deux côtés, reconnecter ; vérifier que tous les messages apparaissent une seule fois.
6. Redémarrer Android, vérifier la persistance et le démarrage automatique si activé.
7. Vérifier la discussion et les paramètres en portrait et paysage.

Les tests hôte vérifient le protocole et le stockage communs ; ils ne simulent pas le comportement réseau du système Android ou ses restrictions d'arrière-plan.
