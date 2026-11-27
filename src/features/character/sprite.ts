import placeholderUrl from "../../../assets/character-placeholder.svg?url";

export type CharacterSprite = {
  readonly url: string;
  readonly width: number;
  readonly height: number;
};

/** Единственная точка замены спрайта на будущие слои или скелет. */
export const CHARACTER_SPRITE: CharacterSprite = {
  url: placeholderUrl,
  width: 400,
  height: 500,
};
