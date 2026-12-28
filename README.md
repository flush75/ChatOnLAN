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
