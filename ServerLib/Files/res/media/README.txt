Handbook media this server adds (0.5.0): pictures named in entry texts ("[img=name|caption]") and the
videos (.ogv, Ogg Theora) and sound tracks (.ogg, Ogg Vorbis) of entries ("video", "audio", "ru.audio" in
Files/static/handbook.json). Clients use their own copy in the game files (StreamingAssets/Handbook) when they
have one and download the rest from here (in 4 MB parts, cached in UserData/MediaCache).
Convert a video: ffmpeg -i in.mp4 -an -vf scale=1280:720 -c:v libtheora -q:v 6 out.ogv
Convert a sound track: ffmpeg -i in.wav -c:a libvorbis -q:a 4 out.ogg
