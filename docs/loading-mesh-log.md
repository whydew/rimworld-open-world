# Loading mesh artifacts

- Investigating stale terrain and fog rectangles after slot recycling. Check section coverage in ChunkSnapshot.DirtySections with the recycle harness.
- Red recycle run missed 6/16 sections at both (50,50) and (0,0). DirtySections now includes both endpoints on each axis and requests adjacent cells around the perimeter.
- Interior coverage reached 16/16. Corrected corner expectations to use Cylinder.Step because the physical map seam can also be a closed window edge.
- Isolated 550 run passed recycle 159/159 (0/16 interior and 0/12 corner sections missed, 899 TPS, 4895 MB private, save/load passed) and seam 31/31, zero errors. Logs, seam captures and test save in maintenance/2026-12-11/loading/{red,green,final}.
