# ChatOnLAN V1.1.6

Messagerie commune et salon vocal collectif P2P sur le réseau local, pour Windows 10 et 11 x64.

## Utilisation

Lancer dist/win-x64-v1.1.6/ChatOnLAN.exe. Aucun runtime .NET ni installation nécessaire. Choisir le pseudo et les notifications, puis ouvrir le chat. Autoriser ChatOnLAN sur le réseau privé si le pare-feu Windows le demande. Les ordinateurs doivent pouvoir communiquer entre eux sur le LAN (UDP 45731 et TCP sur un port dynamique). Fermer la fenêtre masque l'application dans la zone de notification ; Quitter l'arrête.

Les données sont conservées dans %LOCALAPPDATA%/ChatOnLAN. Chaque participant conserve une copie SQLite locale. La découverte se répète toutes les trois secondes. Les clients Windows compatibles transmettent immédiatement les nouveaux messages sur un canal événementiel TCP. Les échanges d'inventaire du protocole 1 restent disponibles pour les clients anciens, dont Android, et pour le rattrapage ou la reconnexion. Les messages sont persistés avant leur transmission.

Entrée insère un saut de ligne. Maj + Entrée envoie le message.

Cliquer sur « En ligne », puis sur « Envoyer un fichier » en face du destinataire compatible. Ce transfert privé reste disponible. Pour partager un fichier dans le salon, utiliser le trombone puis Envoyer. Chaque destinataire Windows V1.1.6 peut télécharger le fichier lorsque son auteur est connecté. La copie partagée est conservée dans history.db.files, les métadonnées dans SQLite. Le nom et la taille restent lisibles sur les anciens clients. Pour un transfert privé, le destinataire dispose de deux minutes pour accepter et choisir un nouveau fichier. Aucun fichier reçu ne s’ouvre automatiquement. Le transfert direct est réservé aux réseaux de confiance.

Les annonces applicatives v1 servent de signal de présence. Après dix secondes sans annonce, Windows retire le participant au prochain contrôle, effectué chaque seconde.

## Compiler et tester

dotnet build src/ChatOnLAN.csproj

dotnet run --project tests/Integration.csproj

dotnet publish src/ChatOnLAN.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -o dist/win-x64-v1.1.6

Les tests d'intégration utilisent deux ou trois instances réseau avec des bases indépendantes sur une même machine. Une validation complémentaire sur des PC Windows 10/11 est nécessaire pour vérifier la configuration du LAN réel et les périphériques audio.

## Architecture

- Program.cs : interface Avalonia et intégration de la zone de notification.
- Network.cs : découverte IPv4, synchronisation historique et livraison événementielle.
- PeerEvents.cs : canal TCP événementiel et temporisation des commandes sonores.
- AppAssets.cs et AppIcon.cs : ressources audio et icônes intégrées à l'application.
- Storage.cs : modèles et stockage SQLite.
- Settings.cs : paramètres et démarrage Windows.
- VoiceRoom.cs : transport UDP vocal, codec Opus, gigue et mixage.
- VoiceAudio.cs : périphériques Windows, capture, lecture et traitement SpeexDSP.
- ChatWindow.Voice.cs : panneau et contrôles vocaux Avalonia.

Le protocole actuel transporte les messages en clair. Les évolutions prévues pourront étendre le modèle de message, le protocole et les services indépendamment de l'interface.

## Salon vocal Windows

Le salon vocal est collectif et utilise des datagrammes UDP directs entre participants. La découverte P2P annonce le port vocal dynamique et un identifiant de session. Le protocole de messagerie historique reste compatible avec V0.1. Autoriser ChatOnLAN sur le réseau privé Windows pour UDP et TCP.

- Rejoindre/Quitter dans le panneau vocal de la discussion.
- Microphone en transmission continue par défaut. Le réglage Push-to-talk permet de maintenir F8 lorsque la fenêtre est active ou de maintenir le bouton Parler.
- Couper micro bloque immédiatement la transmission. Couper écoute met le mix vocal à zéro.
- Le halo vert indique un participant qui parle. Chaque curseur distant règle son volume de 0 à 200 %.
- Les paramètres permettent de choisir les périphériques Windows et d'activer/désactiver les sons d'arrivée et de départ indépendamment des sons des messages écrits.

Le codec Opus encode des trames mono de 20 ms à 48 kHz, avec un débit cible de 64 kbit/s par participant distant. Le mix inclut une file de gigue bornée par participant et la dissimulation des pertes de paquets. SpeexDSP traite les trames du microphone avec réduction du bruit et annulation de l'écho à partir du mix effectivement envoyé à la sortie audio. L'efficacité acoustique dépend des périphériques et de leur latence. Les trames vocales ne sont conservées que temporairement en mémoire. Aucune écriture audio dans SQLite ou sur disque.

### Validation

Le projet tests/Integration.csproj exécute les tests de messagerie V0.1 et le salon vocal avec trois pairs actifs et des signaux synthétiques. Il vérifie également le traitement DSP, la compatibilité des annonces, le mixage, les commandes, les volumes, les notifications, le départ et le retour, et l'absence de stockage des paquets audio. Les nouveaux tests couvrent la réception passive dans Avalonia, le protocole historique compatible Android, les reprises de livraison et les ressources intégrées.

dotnet run --project tests/Integration.csproj

Une validation complémentaire sur trois PC équipés de microphones et de haut-parleurs est nécessaire pour mesurer la qualité acoustique réelle et les performances sur un LAN physique.

## Ressources Windows

Les fichiers MP3 sous assets/ sont intégrés dans l'assembly, y compris dans l'EXE portable. L'icône multi-résolution src/Resources/icone.ico est dérivée de assets/icone.png. La fenêtre et la zone de notification utilisent le même visuel, avec le compteur de messages non lus pour cette dernière.

Le canal événementiel annonce un port TCP dynamique dans le message de découverte v1. Les commandes sonores compatibles utilisent une limite globale de quinze secondes par émetteur et par destinataire. La réception respecte les notifications sonores désactivées et l'écoute coupée du salon vocal.
