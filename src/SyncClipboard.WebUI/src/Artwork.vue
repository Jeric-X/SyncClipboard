<script setup lang="ts">
defineProps<{ name: 'symbols' | 'login' | 'server' }>()
</script>

<template>
  <svg v-if="name === 'symbols'" class="symbols" aria-hidden="true">
    <symbol id="brand" viewBox="0 0 512 512">
      <g
        transform="translate(0.000000,512.000000) scale(0.100000,-0.100000)"
        fill="currentColor"
        stroke="none"
      >
        <path
          d="M3180 4554 c-360 -42 -704 -193 -983 -432 -356 -305 -596 -786 -601
-1207 l-1 -120 168 -3 167 -2 0 83 c0 381 226 800 569 1057 255 192 558 294
871 293 801 -1 1447 -684 1407 -1488 -7 -141 -24 -236 -68 -371 -175 -547
-686 -946 -1256 -981 l-103 -6 0 -169 0 -168 48 0 c76 0 226 19 327 39 356 75
709 282 953 561 197 225 337 505 403 802 30 134 38 470 15 623 -51 350 -215
685 -458 940 -218 228 -442 374 -720 466 -191 64 -285 80 -508 84 -107 2 -211
1 -230 -1z"
        />
        <path
          d="M3235 3920 c-526 -56 -972 -511 -1002 -1022 l-6 -108 172 0 171 0 0
73 c0 92 29 199 83 302 32 62 65 103 142 180 89 90 112 107 205 153 115 57
183 77 290 88 l70 7 0 168 0 169 -27 -1 c-16 -1 -60 -5 -98 -9z"
        />
        <path
          d="M1155 3603 c-563 -51 -1043 -491 -1140 -1047 -17 -99 -20 -334 -5
-436 35 -245 170 -509 355 -696 178 -180 376 -291 625 -351 99 -24 124 -26
443 -30 l337 -5 0 170 0 170 -327 5 c-289 4 -336 6 -398 24 -411 117 -689 454
-712 863 -3 59 0 140 6 185 16 110 69 259 127 357 66 111 211 256 322 322 133
79 321 136 450 136 l52 0 0 170 0 170 -47 -2 c-27 -1 -66 -3 -88 -5z"
        />
        <path
          d="M2395 1898 c-88 -84 -222 -211 -298 -283 l-138 -130 108 -117 c59
-64 115 -116 123 -117 8 0 56 38 105 86 l90 86 3 -427 2 -426 170 0 170 0 2
425 3 425 97 -90 96 -90 111 117 c61 64 111 122 111 128 0 7 -21 32 -47 55
-27 24 -84 77 -128 119 -257 245 -413 391 -416 391 -2 0 -76 -69 -164 -152z"
        />
      </g>
    </symbol>
    <symbol id="cloud" viewBox="0 0 24 24">
      <path d="M7 19a5 5 0 0 1-1-9.9 6.5 6.5 0 0 1 12.6 1.5A4.25 4.25 0 0 1 18 19Z" />
    </symbol>
    <symbol id="moon" viewBox="0 0 24 24">
      <path d="M20.8 14.2A9.1 9.1 0 0 1 9.8 3.1a9.1 9.1 0 1 0 11 11.1Z" />
    </symbol>
    <symbol id="sun" viewBox="0 0 24 24">
      <circle cx="12" cy="12" r="4.2" />
      <path d="M12 2v2m0 16v2M2 12h2m16 0h2M5 5l1.5 1.5m11 11L19 19M5 19l1.5-1.5m11-11L19 5" />
    </symbol>
    <symbol id="person" viewBox="0 0 24 24">
      <circle cx="12" cy="7.5" r="4" />
      <path d="M4.5 20.5v-1c0-6.7 15-6.7 15 0v1Z" />
    </symbol>
    <symbol id="lock" viewBox="0 0 24 24">
      <rect x="5" y="10" width="14" height="11" rx="3" />
      <path d="M8 10V7a4 4 0 1 1 8 0v3m-4 5v1.5" />
    </symbol>
    <symbol id="eye" viewBox="0 0 24 24">
      <path d="M2 12Q12-3 22 12 12 27 2 12Z" />
      <circle cx="12" cy="12" r="3" />
    </symbol>
    <symbol id="hide" viewBox="0 0 24 24">
      <path d="m3 3 18 18M6 7.2Q3.7 9 2 12q7 10.5 15.6 4.9M10 5q7-1 12 7l-2.2 2.8M9.8 10A3 3 0 0 0 14 14.2" />
    </symbol>
    <symbol id="exit" viewBox="0 0 24 24">
      <path d="M10 4H5a2 2 0 0 0-2 2v12a2 2 0 0 0 2 2h5M9 12h12m-5-5 5 5-5 5" />
    </symbol>
    <symbol id="language" viewBox="0 0 24 24">
      <path d="M3 5h12M9 3v2M12 5C11 10 8 14 3 16M5 9c1 2 3 4 6 5m1 7 5-12 5 12m-8-4h6" />
    </symbol>
    <symbol id="system" viewBox="0 0 24 24">
      <rect x="2" y="4" width="20" height="13" rx="2" />
      <path d="M12 17v4m-5 0h10" />
    </symbol>
  </svg>
  <svg v-else-if="name === 'login'" class="art" viewBox="0 0 252 133" aria-hidden="true">
    <defs>
      <linearGradient id="glass" x2="0.85" y2="1">
        <stop stop-color="currentColor" stop-opacity=".045" />
        <stop offset="1" stop-color="currentColor" stop-opacity=".21" />
      </linearGradient>
    </defs>
    <ellipse cx="126" cy="118" rx="98" ry="6" fill="currentColor" fill-opacity=".07" stroke="none" />
    <g stroke-opacity=".36" stroke-dasharray="2 5"><path d="M30 70Q62-10 150 29M160 92Q220 101 227 56" /></g>
    <path stroke-opacity=".5" d="M54 36h8m-4-4v8M226 81h7m-3.5-3.5v7M24 96h6m-3-3v6" />
    <g transform="translate(76 34)">
      <rect width="118" height="72" rx="8" fill="var(--surface)" />
      <rect
        x="5"
        y="5"
        width="108"
        height="62"
        rx="4"
        fill="url(#glass)"
        stroke-opacity=".35"
        stroke-width="1"
      />
      <use href="#brand" x="37" y="14" width="44" height="44" />
      <path d="M-10 73h138q0 9-11 9H1q-11 0-11-9Z" fill="var(--surface)" />
      <path d="M-10 73h138q0 9-11 9H1q-11 0-11-9Z" fill="url(#glass)" />
      <path d="M48 76h22" stroke-opacity=".55" />
    </g>
    <g transform="translate(45 54)">
      <rect width="36" height="65" rx="7" fill="var(--surface)" />
      <rect width="36" height="65" rx="7" fill="url(#glass)" />
      <path d="M14 5h8m-9 55h10" />
      <path d="M10 29a9 9 0 0 1 15-3l1 3m-4 0h4v-5M26 36a9 9 0 0 1-15 3l-1-3m4 0h-4v5" />
    </g>
    <g transform="translate(19 42) rotate(-12)">
      <rect width="16" height="18" rx="3" fill="currentColor" fill-opacity=".1" />
      <path d="M4 5h8M4 9h8M4 13h5" stroke-width="1.5" />
    </g>
    <g transform="translate(209 26) rotate(12)">
      <rect width="24" height="20" rx="4" fill="var(--surface)" />
      <circle cx="7" cy="6" r="1.6" fill="currentColor" stroke="none" />
      <path d="m1 16 6-6 4 4 6-7 7 8v1q0 4-4 4H4q-3 0-3-4Z" fill="currentColor" fill-opacity=".15" />
    </g>
    <circle cx="175" cy="16" r="2" stroke-opacity=".45" />
    <circle cx="106" cy="12" r="2.5" stroke="none" fill="currentColor" fill-opacity=".4" />
  </svg>
  <svg v-else class="server-art" viewBox="0 0 226 139" aria-hidden="true">
    <defs>
      <linearGradient id="tint" x2="0.8" y2="1">
        <stop stop-color="currentColor" stop-opacity=".045" />
        <stop offset="1" stop-color="currentColor" stop-opacity=".22" />
      </linearGradient>
      <g id="rack">
        <rect width="89" height="24" rx="7" fill="var(--surface)" />
        <rect width="89" height="24" rx="7" fill="url(#tint)" />
        <circle cx="13" cy="12" r="2.4" fill="currentColor" stroke="none" />
        <circle cx="22" cy="12" r="2.4" fill="currentColor" fill-opacity=".4" stroke="none" />
        <path d="M57 12h20" stroke-width="2.5" />
      </g>
    </defs>
    <ellipse cx="112" cy="124" rx="84" ry="6" fill="currentColor" fill-opacity=".08" stroke="none" />
    <path d="M33 92Q8 50 83 38M139 33Q221 20 194 86" stroke-dasharray="2 5" stroke-opacity=".4" />
    <path d="M41 33h9m-4.5-4.5v9m150 29h8m-4-4v8M22 104h6m-3-3v6m126-91h6m-3-3v6" stroke-opacity=".55" />
    <circle cx="70" cy="22" r="2" stroke-opacity=".45" />
    <circle cx="184" cy="95" r="3" stroke-opacity=".45" />
    <path d="M80 83a22 22 0 0 1-1-44A33 33 0 0 1 142 42a21 21 0 0 1 4 41Z" fill="var(--surface)" />
    <path d="M80 83a22 22 0 0 1-1-44A33 33 0 0 1 142 42a21 21 0 0 1 4 41Z" fill="url(#tint)" />
    <use href="#brand" width="40" height="40" x="90" y="22" />
    <use href="#rack" x="63" y="68" />
    <use href="#rack" x="63" y="97" />
    <g transform="translate(140 78) rotate(10 20 23)">
      <path d="M20 0Q29 7 40 8v14Q40 39 20 48 0 39 0 22V8Q10 7 20 0Z" fill="var(--surface)" />
      <path d="M20 0Q29 7 40 8v14Q40 39 20 48 0 39 0 22V8Q10 7 20 0Z" fill="url(#tint)" />
      <path d="M11 23l6 6 12-13" stroke-width="3" />
    </g>
  </svg>
</template>
